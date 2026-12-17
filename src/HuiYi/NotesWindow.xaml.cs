using HuiYi.Localization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

/// The live notes window: subtitles as a running transcript, and the notes the AI keeps. A panel
/// that never takes focus from the meeting app and stays out of screen captures unless the user
/// lets it show (then it wears a badge).
public partial class NotesWindow : Window
{
    private readonly AppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? sessionId;
    private DateTime startedAt;
    private MeetingEndWatch.Pending? pending;
    private bool placed;
    private string speakDraft = "";
    private bool syncingOpacity = true;

    public NotesWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        ApplyOpacity();
        LinesList.ItemsSource = lines;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        SourceInitialized += (_, _) =>
        {
            Native.MakeNonActivating(this);
            ApplyCapturable();
            ApplyOpacity();
        };
        // Any blank spot moves the panel, not only the header: its margins, the tabs row, the strip at
        // the bottom. Controls and the scrolling transcript / notes keep their own clicks.
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && !InsideInteractive(e.OriginalSource as DependencyObject)) DragMove();
        };
        Header.SizeChanged += (_, _) => FitHeader();
        HeaderRight.SizeChanged += (_, _) => FitHeader();
        OnAirPill.SizeChanged += (_, _) => FitHeader();
        model.LineChanged += OnLine;
        // Speaker names (the user's or the AI's) change labels on lines already shown.
        model.Store.Changed += () => Dispatcher.BeginInvoke(() => OnLine(""));
        model.Subtitle += OnSubtitle;
        model.NotesChanged += RenderNotes;
        model.CoachChanged += RenderTips;
        model.StateChanged += RenderTips;
        model.SpeakChanged += RenderSpeak;
        model.StateChanged += RenderSpeak;
        model.StateChanged += RenderTranslate;
        model.StateChanged += RenderMic;
        model.StateChanged += RenderPauseState;
        model.StateChanged += RenderNotes;
        clock.Tick += (_, _) => Tick();
        RenderTranslate();
        RenderMic();
        RenderPauseState();
    }

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnLine("");
        RenderNotes();
        RenderSpeak();
        RenderTips();
    }

    /// The translation switch follows the setting (it can change from the tray or settings too);
    /// switched off, the transcript shows only what was said.
    private void RenderTranslate()
    {
        TranslateSwitch.IsChecked = model.Settings.TranslationOn;
        OnLine("");
    }

    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateSwitch.IsChecked == true);

    /// The microphone button: a mic, or a crossed-out one in red while it is closed.
    private void RenderMic()
    {
        var on = model.Settings.ListenMic;
        MicIcon.Text = on ? "" : "";
        MicBtn.Foreground = on ? Theme.NightMuted : MicOffBrush;
        UiText.Set(MicBtn, "ToolTip", () => on
            ? L.T("麦克风开着：点一下闭麦，只听电脑里的声音")
            : L.T("麦克风已关闭：点一下开启，同时收听你和会议室里的声音"));
        if (ReadyPanel.Visibility == Visibility.Visible) RenderFrom();
    }

    private static readonly System.Windows.Media.Brush MicOffBrush = Frozen(0xFF, 0x6B, 0x78);

    private void Mic_Click(object sender, RoutedEventArgs e) => model.SetMic(!model.Settings.ListenMic);

    private void Pause_Click(object sender, RoutedEventArgs e) => model.TogglePaused();

    private void RenderPauseState()
    {
        if (!model.IsListening) return;
        var paused = model.IsPaused;
        LiveDot.Visibility = Visibility.Visible;
        LiveDot.Fill = paused ? PauseDotBrush : LiveDotBrush;
        UiText.Set(StateText, "Text", () => paused ? L.T("已暂停") : L.T("收听中"));
        StateText.Foreground = paused ? PauseTextBrush : OnAirText;
        OnAirPill.Background = paused ? PauseFillBrush : OnAirFill;
        PauseBtn.Visibility = Visibility.Visible;
        UiText.Set(PauseBtn, "Content", () => paused ? L.T("继续") : L.T("暂停"));
        UiText.Set(PauseBtn, "ToolTip", () => paused ? L.T("继续收听本场会议") : L.T("暂停收听（不结束本场会议）"));
        PauseBtn.Foreground = paused ? PauseTextBrush : OnAirText;
        if (paused) LivePanel.Visibility = Visibility.Collapsed;
        Tick();
        FitHeader();
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).SetDisplay(DisplayMode.Subtitles);

    public void ApplyCapturable()
    {
        Native.SetCapturable(this, !model.Settings.HideFromCaptures);
        Shared.Visibility = model.Settings.HideFromCaptures ? Visibility.Visible : Visibility.Collapsed;
        FitHeader();
    }

    public void ApplyOpacity()
    {
        var value = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        Opacity = value;
        var pct = Math.Round(value * 100);
        syncingOpacity = true;
        if (QuickOpacitySlider != null) QuickOpacitySlider.Value = pct;
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{pct:0}%";
        syncingOpacity = false;
    }

    private void OpacityBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyOpacity();
        OpacityPopup.IsOpen = !OpacityPopup.IsOpen;
    }

    private void QuickOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{QuickOpacitySlider.Value:0}%";
        if (syncingOpacity) return;
        model.Settings.OverlayOpacity = AppSettings.ClampOpacity(QuickOpacitySlider.Value / 100.0);
        model.SaveSettings();
        ((App)Application.Current).ApplyOverlayOpacity();
    }

    /// 对方看不到 keeps only its eye when the words would not fit beside the buttons
    /// (a narrow panel, or 开始新会议 showing); the tooltip still says what it means.
    private void FitHeader()
    {
        if (Shared.Visibility != Visibility.Visible || Header.ActualWidth <= 0) return;
        SharedText.Visibility = Visibility.Visible;
        // Measure again with the words in: without this the cached size (maybe without them) comes back.
        for (DependencyObject? d = SharedText; d != null && d != Header; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            (d as UIElement)?.InvalidateMeasure();
        HeaderLeft.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = Header.ActualWidth - HeaderRight.ActualWidth - HeaderRight.Margin.Left;
        if (HeaderLeft.DesiredSize.Width > room) SharedText.Visibility = Visibility.Collapsed;    }

    /// Top right of the work area, fully on screen (shorter than the screen when it must be).
    private void PlaceTopRight()
    {
        var area = SystemParameters.WorkArea;
        Height = Math.Min(Height, area.Height - 48);
        Left = area.Right - Width - 24;
        Top = area.Top + 24;
    }

    /// Opened from the tray with no meeting going: the panel waits, and nothing records until
    /// 开始会议 (unless the user chose 单击直接开始收听 in settings).
    public void ShowReady()
    {
        var first = !placed;
        if (first)
        {
            PlaceTopRight();
            placed = true;
        }
        RenderFrom();
        ReadyPanel.Visibility = Visibility.Visible;
        // Nothing behind the button: not the last meeting's transcript, not its notes.
        LinesScroll.Visibility = Visibility.Hidden;
        NotesScroll.Visibility = Visibility.Hidden;
        TipsPanel.Visibility = Visibility.Collapsed;
        LiveDot.Visibility = Visibility.Collapsed;
        UiText.Set(StateText, "Text", () => L.T("未开始"));
        StateText.Foreground = Theme.NightMuted;
        OnAirPill.Background = Theme.NightRaised;
        ClockText.Text = DateTime.Now.ToString("HH:mm");
        clock.Stop();
        PauseBtn.Visibility = Visibility.Collapsed;
        StopBtn.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Collapsed;
        ModeBtn.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        Show();
        if (first) PlaceTopRight();
    }

    private void RenderFrom()
    {
        ReadyText.Text = model.Settings.ListenMic
            ? L.T("点「开始会议」后，会译同时收听电脑里的声音和你的麦克风，实时出字幕、整理纪要。")
            : L.T("点「开始会议」后，会译开始收听电脑里的声音，实时出字幕、整理纪要。");
        if (model.Settings.UseRemoteAsr)
        {
            var preset = RemoteAsrPresets.Find(model.Settings.RemoteAsr.Provider);
            ReadyModelBadge.Visibility = Visibility.Visible;
            ReadyModelText.Text = L.F("当前模型：远程 · {0}", L.T(preset.NameKey));
        }
        else if (AsrModels.IsWhisper(model.ActiveAsrModel))
        {
            ReadyModelBadge.Visibility = Visibility.Visible;
            ReadyModelText.Text = L.F("当前模型：{0}", L.T(AsrModels.InfoOf(model.ActiveAsrModel).NameKey));
        }
        else
        {
            ReadyModelBadge.Visibility = Visibility.Collapsed;
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening) return;
        await ((App)Application.Current).StartListening();
    }

    public void ShowNoFocus()
    {
        ReadyPanel.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Collapsed;
        ShowTab();
        var first = !placed;
        if (first)
        {
            PlaceTopRight();
            placed = true;
        }
        if (model.LiveSessionId != sessionId)
        {
            // A new meeting: start from an empty page.
            sessionId = model.LiveSessionId;
            startedAt = DateTime.Now;
            lines.Clear();
            LivePanel.Visibility = Visibility.Collapsed;
            EndBanner.Visibility = Visibility.Collapsed;
            TabLines.IsChecked = true;
        }
        StopBtn.Visibility = Visibility.Visible;
        ModeBtn.Visibility = Visibility.Visible;
        RenderPauseState();
        clock.Start();
        ApplyOpacity();
        RenderNotes();
        RenderSpeak();
        RenderTips();
        Show();
        // Windows may place a tool window on its own the first time it appears: put it back.
        if (first) PlaceTopRight();
    }

    /// Developer snapshot: show a stored meeting's lines and notes as the live panel would.
    public void Preview(string id, bool notesTab)
    {
        sessionId = id;
        if (model.Store.Snapshot(id) is { } s) LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
        RefreshScratchpadDot();
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        model.Notes.Show(id);
        RenderNotes();
        model.Coach.Show(id);
        RenderTips();
        TabNotes.IsChecked = notesTab;
        TabLines.IsChecked = !notesTab;
        ClockText.Text = "12:34";
        ModeBtn.Visibility = Visibility.Visible;
    }

    /// Developer snapshot: the 对方看不到 mark, as when hidden from captures.
    public void PreviewShared()
    {
        Shared.Visibility = Visibility.Visible;
        UpdateLayout();
        FitHeader();
    }

    // Listening: a red recording dot on the panel's own indigo; paused: warm amber.
    private static readonly System.Windows.Media.Brush OnAirFill = Frozen(0x2C, 0x31, 0x48);
    private static readonly System.Windows.Media.Brush OnAirText = Frozen(0xE8, 0xEA, 0xF2);
    private static readonly System.Windows.Media.Brush LiveDotBrush = Frozen(0xFF, 0x5C, 0x6C);
    private static readonly System.Windows.Media.Brush PauseFillBrush = Frozen(0x3A, 0x2F, 0x22);
    private static readonly System.Windows.Media.Brush PauseTextBrush = Frozen(0xF3, 0xC9, 0x95);
    private static readonly System.Windows.Media.Brush PauseDotBrush = Frozen(0xE6, 0xA2, 0x3C);

    private static System.Windows.Media.Brush Frozen(byte r, byte g, byte b)
    {
        var x = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }

    public void OnStopped()
    {
        clock.Stop();
        LiveDot.Visibility = Visibility.Collapsed;
        UiText.Set(StateText, "Text", () => model.Ai.HasKey ? L.T("已结束 · 正在整理纪要") : L.T("已结束"));
        StateText.Foreground = Theme.NightMuted;
        OnAirPill.Background = Theme.NightRaised;
        PauseBtn.Visibility = Visibility.Collapsed;
        StopBtn.Visibility = Visibility.Collapsed;
        ModeBtn.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Visible;
        LivePanel.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        // The notes are being rewritten over the whole meeting: show them.
        if (IsVisible && model.Ai.HasKey) TabNotes.IsChecked = true;
    }

    private void Tick()
    {
        var elapsed = model.Meeting?.IsListening == true
            ? model.Meeting.ElapsedSeconds
            : (DateTime.Now - startedAt).TotalSeconds;
        ClockText.Text = TranscriptExport.Clock(elapsed);
        if (pending != null)
        {
            var left = Math.Max(0, (int)(pending.Deadline - DateTime.Now).TotalSeconds);
            var why = pending.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("看起来 {0} 的会议已经结束", a.Name) : L.T("已经有一阵没人说话了");
            UiText.Set(EndText, "Text", () => L.F("{0}，{1} 秒后自动结束本场记录。", why, left));
        }
    }

    internal Rect EndContinueBounds(System.Windows.Media.Matrix toDip)
    {
        if (!KeepGoingBtn.IsVisible) return Rect.Empty;
        return new Rect(toDip.Transform(KeepGoingBtn.PointToScreen(new Point(0, 0))),
            toDip.Transform(KeepGoingBtn.PointToScreen(new Point(KeepGoingBtn.ActualWidth, KeepGoingBtn.ActualHeight))));
    }

    public void ShowEndPending(MeetingEndWatch.Pending? p)
    {
        pending = p;
        EndBanner.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
        Tick();
    }

    /// A click on a speaker's name: reassign this line's speaker or rename them for the whole meeting.
    private void Who_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || sessionId is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, this, model, id, vm, () =>
        {
            if (model.Store.Snapshot(id) is { } s)
                LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
            RefreshScratchpadDot();
        });
    }

    private void Star_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || sessionId is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
    }

    private async void Snip_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var wasVisible = IsVisible;
        if (wasVisible) Hide();
        await Task.Delay(120);
        byte[]? png = null;
        try { png = ScreenSnipWindow.Capture(); }
        finally { if (wasVisible) Show(); }
        if (png == null) return;
        var elapsed = Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds);
        model.AttachSnapshot(id, elapsed, png);
    }

    private void Scratchpad_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || model.Store.Snapshot(id) is not { } s) return;
        new ScratchpadWindow(s, text =>
        {
            model.Store.SetUserNotes(id, text);
            RefreshScratchpadDot();
        }).ShowDialog();
    }

    private void RefreshScratchpadDot()
    {
        var hasNotes = sessionId != null && !string.IsNullOrWhiteSpace(model.Store.Snapshot(sessionId)?.UserNotes);
        ScratchpadDot.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLine(string id)
    {
        if (sessionId == null) return;
        var atBottom = LinesScroll.VerticalOffset >= LinesScroll.ScrollableHeight - 30;
        if (model.Store.Snapshot(sessionId) is { } s) LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (atBottom) LinesScroll.ScrollToEnd();
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (!IsVisible) return;
        // Only the line being said shows here; finished lines are in the list.
        if (s.Live)
        {
            var atBottom = LinesScroll.VerticalOffset >= LinesScroll.ScrollableHeight - 30;
            LivePanel.Visibility = Visibility.Visible;
            EmptyHint.Visibility = Visibility.Collapsed;
            LiveSrc.Text = s.Partial;
            LiveDst.Text = model.Settings.TranslationOn ? s.PartialTranslation : "";
            LiveDst.Visibility = LiveDst.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UiText.Set(LiveWho, "Text", () => L.T("正在说…"));
            if (atBottom) LinesScroll.ScrollToEnd();
        }
        else
        {
            LivePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderNotes()
    {
        var n = model.Notes;
        NotesHost.Content = n.Notes.IsEmpty
            ? new System.Windows.Controls.TextBlock
            {
                FontSize = 13, Foreground = Theme.NightMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
                Text = !model.Ai.HasKey ? L.T("在「设置 › AI 服务」里接入一个大模型，开会时就会自动整理纪要。")
                    : model.Settings.LiveNotes ? L.T("聊上几句后，AI 会在这里整理纪要，之后大约每 45 秒刷新一次。")
                    : L.T("开会时不实时整理纪要，会议结束后会整理一次（可以在「设置 › AI 服务」里打开）。"),
            }
            : NotesRenderer.Build(n.Notes, (n.ShownId is { } shown ? model.Store.Get(shown)?.StartedAt : null) ?? DateTime.Now,
                names: n.ShownId is { } named && model.Store.Snapshot(named) is { } s ? SpeakerLabels.Names(s) : null,
                localizeHeadings: model.TemplateFor(n.ShownId is { } templateSession ? model.Store.Get(templateSession) : null).BuiltIn,
                displayMode: model.SpeakerDisplayFor(n.ShownId is { } ds ? model.Store.Get(ds) : null));
        UiText.Set(NotesState, "Text", () => n.Status switch
        {
            NotesEngine.State.Updating => L.T("纪要整理中…"),
            NotesEngine.State.RateLimited => L.T("请求太多，稍后再试"),
            NotesEngine.State.InvalidKey => L.T("AI 服务的 key 不可用"),
            NotesEngine.State.Failed => L.T("纪要这次没刷新"),
            _ => "",
        });
    }

    // Whether the virtual cable is there, as last read off the UI thread: reading it asks Windows about
    // every audio device, and this redraws on every state change of the meeting.
    private bool? cable;
    private DateTime cableRead;

    private void CheckCable()
    {
        if (DateTime.Now - cableRead < TimeSpan.FromSeconds(15)) return;
        cableRead = DateTime.Now;
        _ = Task.Run(() => VirtualCable.Installed).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && cable != t.Result) Dispatcher.BeginInvoke(() => { cable = t.Result; RenderSpeak(); });
        });
    }

    private void RenderSpeak()
    {
        var on = model.Settings.SpeakEnabled;
        SpeakSection.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        var key = model.Settings.SpeakKey == SpeakKey.RightAlt ? L.T("右 Alt") : L.T("右 Ctrl");
        var state = model.Speak?.Status ?? SpeakEngine.State.Idle;
        CheckCable();
        SpeakDot.Fill = state == SpeakEngine.State.Idle ? Theme.NightMuted : Theme.Primary;
        UiText.Set(SpeakText, "Text", () => state switch
        {
            SpeakEngine.State.Recording => L.T("录音中 · 松开按键后翻译"),
            SpeakEngine.State.Working => L.T("正在翻译…"),
            SpeakEngine.State.Speaking => L.T("正在播报给对方"),
            _ => cable == false ? L.T("同声传译：需要先安装虚拟麦克风（设置 › 同声传译）")
                : L.F("同声传译：按住 {0} 说，松开后译成{1}播报", key, L.T(Languages.ChineseName(model.Speak?.Target() ?? "en"))),
        });
        SpeakInputBar.Visibility = cable == false ? Visibility.Collapsed : Visibility.Visible;
        var idle = state == SpeakEngine.State.Idle;
        SpeakSendBtn.IsEnabled = idle;
        SpeakInputBox.IsEnabled = idle;
        SpeakInputBox.Opacity = idle ? 1.0 : 0.6;
        RenderSpeakDraft();
    }

    private void RenderSpeakDraft()
    {
        if (string.IsNullOrWhiteSpace(speakDraft))
        {
            UiText.Set(SpeakInputText, "Text", () => L.T("输入文字，转译后播报给对方…"));
            SpeakInputText.Foreground = Frozen(0x6E, 0x74, 0x88);
        }
        else
        {
            UiText.Set(SpeakInputText, "Text", () => speakDraft);
            SpeakInputText.Foreground = Frozen(0xE8, 0xEA, 0xF2);
        }
    }

    private void SpeakInput_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenSpeakInput();
    }

    private void SpeakSend_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(speakDraft))
        {
            var text = speakDraft;
            if (model.Speak?.SpeakText(text) == true)
            {
                speakDraft = "";
                RenderSpeakDraft();
            }
            return;
        }
        OpenSpeakInput();
    }

    private void OpenSpeakInput()
    {
        if (model.Speak == null || model.Speak.Status != SpeakEngine.State.Idle) return;
        var at = SpeakInputBar.PointToScreen(new Point(0, 0));
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            at = target.TransformFromDevice.Transform(at);
        SpeakInputWindow.Open(
            at,
            SpeakInputBar.ActualWidth,
            speakDraft,
            model.Settings.HideFromCaptures,
            model.Settings.OverlayOpacity,
            text => model.Speak?.SpeakText(text),
            draft =>
            {
                speakDraft = draft;
                RenderSpeakDraft();
            });
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        // Waiting for 开始会议: the tabs don't uncover the last meeting behind the button.
        if (LinesScroll == null || TipsPanel == null || ReadyPanel.Visibility == Visibility.Visible) return;
        ShowTab();
        if (TabTips.IsChecked == true) RenderTips();
    }

    private void ShowTab()
    {
        var notes = TabNotes.IsChecked == true;
        var tips = TabTips.IsChecked == true;
        LinesScroll.Visibility = notes || tips ? Visibility.Collapsed : Visibility.Visible;
        NotesScroll.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
        TipsPanel.Visibility = tips ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 会中助理 (提示) ──────────────────────────────────────────────

    /// The newest tip the user has seen on the 提示 tab: a newer one lights the dot on the tab.
    private string? seenTipId;

    private static readonly System.Windows.Media.Brush TipCard = Frozen(0x25, 0x29, 0x39);
    private static readonly System.Windows.Media.Brush TipCardDone = Frozen(0x1F, 0x22, 0x31);

    private static (string Label, System.Windows.Media.Brush Brush) TipKind(string kind) => kind switch
    {
        "question" => (L.T("追问"), Frozen(0x7C, 0x8B, 0xFF)),
        "risk" => (L.T("风险"), Frozen(0xF3, 0xA9, 0x5C)),
        "offtopic" => (L.T("跑题"), Frozen(0xE0, 0x7A, 0x8A)),
        _ => (L.T("建议"), Frozen(0x22, 0xB0, 0x7D)),
    };

    private void RenderTips()
    {
        if (TipsHost == null) return;
        var coach = model.Coach;
        var tips = coach.Tips;
        var onTab = TabTips.IsChecked == true && TipsPanel.Visibility == Visibility.Visible;
        if (onTab) seenTipId = tips.FirstOrDefault()?.Id;
        TipsDot.Visibility = !onTab && tips.Count > 0 && tips[0].Id != seenTipId && tips[0].State == CoachTipStates.New
            ? Visibility.Visible : Visibility.Collapsed;
        var hasAgenda = coach.Agenda.Length > 0;
        UiText.Set(AgendaBtnText, "Text", () => hasAgenda ? L.T("议程 ✓") : L.T("议程"));
        var live = model.IsListening && coach.ShownId == sessionId;
        TipsRefreshBtn.IsEnabled = live && model.Settings.CoachOn && model.Ai.HasKey && !coach.IsBusy;
        AgendaBtn.IsEnabled = sessionId != null;
        var status = coach.Status;
        UiText.Set(TipsState, "Text", () => !model.Settings.CoachOn ? L.T("会中助理已关闭（设置 › AI 服务）")
            : !model.Ai.HasKey ? L.T("接入大模型后才有提示")
            : status switch
            {
                CoachEngine.State.Updating => L.T("正在看会议进展…"),
                CoachEngine.State.RateLimited => L.T("请求太多，稍后再试"),
                CoachEngine.State.Failed => L.T("这次没拿到提示，稍后会再试"),
                _ => "",
            });

        TipsHost.Children.Clear();
        if (tips.Count == 0)
        {
            TipsHost.Children.Add(UiText.Bind(new TextBlock
            {
                FontSize = 13, Foreground = Theme.NightMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0),
            }, ("Text", () => L.F("聊上几句后，这里会给出该追问的问题、风险和跑题提醒，大约每 {0} 秒看一次。",
                CoachPrompt.ClampInterval(model.Settings.CoachIntervalSeconds)))));
            return;
        }
        foreach (var tip in tips) TipsHost.Children.Add(BuildTip(tip));
    }

    private FrameworkElement BuildTip(CoachTip tip)
    {
        var done = tip.State != CoachTipStates.New;
        var (label, brush) = TipKind(tip.Kind);
        var head = new DockPanel();
        var chip = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 0, 6, 1), BorderBrush = brush, BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = label, Foreground = brush, FontSize = 11 },
            VerticalAlignment = VerticalAlignment.Center,
        };
        head.Children.Add(chip);
        if (tip.At is { } at)
        {
            var time = new TextBlock
            {
                Text = TranscriptExport.Clock(at), Foreground = Theme.NightMuted, FontSize = 11, Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, TextDecorations = TextDecorations.Underline,
            };
            UiText.Set(time, "ToolTip", () => L.T("在逐字稿里看这一段"));
            time.MouseLeftButtonUp += (_, e) => { e.Handled = true; JumpTo(at); };
            head.Children.Add(time);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(TipAction(tip, CoachTipStates.Asked, tip.State == CoachTipStates.Asked ? L.T("已用 ✓") : L.T("用了")));
        actions.Children.Add(TipAction(tip, CoachTipStates.Ignored, tip.State == CoachTipStates.Ignored ? L.T("已忽略") : L.T("忽略")));
        head.Children.Add(actions);

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(new TextBlock
        {
            Text = tip.Text, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0),
            Foreground = done ? Theme.NightMuted : Theme.NightText,
            TextDecorations = tip.State == CoachTipStates.Ignored ? TextDecorations.Strikethrough : null,
        });
        return new Border
        {
            Background = done ? TipCardDone : TipCard, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 8, 8),
            Margin = new Thickness(0, 0, 0, 8), Child = body,
        };
    }

    private Button TipAction(CoachTip tip, string state, string text)
    {
        var b = new Button
        {
            Content = text, Style = (Style)FindResource("NightBtn"), Background = System.Windows.Media.Brushes.Transparent,
            BorderBrush = System.Windows.Media.Brushes.Transparent, Foreground = Theme.NightMuted, Padding = new Thickness(6, 1, 6, 1),
            FontSize = 11, Margin = new Thickness(2, 0, 0, 0),
        };
        b.Click += (_, _) => model.Coach.SetTipState(tip.Id, state);
        return b;
    }

    /// A tip's time: over to the transcript, at the line said then.
    private void JumpTo(double seconds)
    {
        var target = lines.LastOrDefault(l => l.T <= seconds + 1) ?? lines.FirstOrDefault();
        TabLines.IsChecked = true;
        if (target == null) return;
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement row)
            row.BringIntoView();
    }

    private void TipsRefresh_Click(object sender, RoutedEventArgs e) => model.Coach.RefreshNow();

    private void Agenda_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id) return;
        if (model.Coach.ShownId != id) model.Coach.Show(id);
        new AgendaWindow(model.Coach.Agenda, model.Coach.Carried, text => model.Coach.SetAgenda(text)).ShowDialog();
    }

    private void Stop_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).RequestEndMeeting(model.ListeningRun, sender as FrameworkElement);

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        if (model.IsListening) ((App)Application.Current).PanelHidden();
    }

    private void KeepGoing_Click(object sender, RoutedEventArgs e)
    {
        model.KeepGoing();
        ShowEndPending(null);
    }

    private static bool InsideInteractive(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase or Slider or System.Windows.Controls.Primitives.ScrollBar
                or ScrollViewer or ComboBox or System.Windows.Controls.Primitives.ResizeGrip) return true;
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }
}
