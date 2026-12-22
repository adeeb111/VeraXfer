using Veraxfer.Engine.Agents;

namespace Veraxfer.App;

/// <summary>AI apps and agents (VeraXfer.exe --mcp): through AppDoor, whose card asks you before anything starts (AppDoorHost).</summary>
internal sealed partial class MainForm
{
    private void StartAgents() =>
        AppDoorHost.Start(_manager, OnWindowAsync, m =>
        {
            try { if (!IsDisposed) BeginInvoke(() => Ask.AskWindow.ForAgents(_manager, m)); }
            catch (InvalidOperationException) { }
        });

    /// <summary>Runs a step on the window's thread, where the engine is used, and gives back its result or its error.</summary>
    private Task<object?> OnWindowAsync(Func<object?> step)
    {
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Run()
        {
            try { done.SetResult(step()); }
            catch (Exception ex) { done.SetException(ex); }
        }
        if (IsDisposed || Disposing) done.SetException(new AgentRefusedException("VeraXfer is closing."));
        else if (InvokeRequired)
        {
            try { BeginInvoke(Run); }
            catch (InvalidOperationException) { done.TrySetException(new AgentRefusedException("VeraXfer is closing.")); }
        }
        else Run();
        return done.Task;
    }
}
