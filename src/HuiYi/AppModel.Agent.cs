using HuiYi.Cli;

namespace HuiYi.App;

/// Asking the user on behalf of an AI assistant (`huiyi mcp`): one question on screen at a time.
public sealed partial class AppModel
{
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
            await closed.Task;
            if (window.Allowed) Log.Debug($"agent: {ask.Kind} allowed");
            else ct.ThrowIfCancellationRequested();
            return window.Allowed ? AgentAnswer.Allowed : AgentAnswer.Declined;
        }
        finally { agentAsks.Release(); }
    }
}
