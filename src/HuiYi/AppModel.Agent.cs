using HuiYi.Cli;

namespace HuiYi.App;

/// Asking the user on behalf of an AI assistant (the one in AssistantWindow, or one using `huiyi mcp`): one question on screen at a time.
public sealed partial class AppModel
{
    /// A question to the user came up (true) or was answered (false). Raised on the UI thread.
    public event Action<bool>? AgentAsking;

    private readonly SemaphoreSlim agentAsks = new(1, 1);

    async Task<AgentAnswer> ICliApp.AskUser(AgentAsk ask, CancellationToken ct)
    {
        await agentAsks.WaitAsync(ct);
        try
        {
            var window = new AgentAskWindow(ask, Settings.HideFromCaptures);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            // No answer in time, or the assistant hung up: the question goes away.
            using var gone = ct.Register(() => ui.BeginInvoke(window.Close));
            window.Show();
            AgentAsking?.Invoke(true);
            try { await closed.Task; }
            finally { AgentAsking?.Invoke(false); }
            if (window.Allowed) Log.Debug($"agent: {ask.Kind} allowed");
            else ct.ThrowIfCancellationRequested();
            return window.Allowed ? AgentAnswer.Allowed : AgentAnswer.Declined;
        }
        finally { agentAsks.Release(); }
    }
}
