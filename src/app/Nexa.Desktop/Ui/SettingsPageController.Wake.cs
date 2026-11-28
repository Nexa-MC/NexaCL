using Nexa.Xsr;
using Nexa.Xsr.State;

namespace Nexa.Desktop.Ui;

internal static class SettingsPresentationState
{
    public static readonly XsrSemanticId WakeKey = XsrSemanticId.Parse("ui.settings.wake");
    public static void DeclareState(XsrStateStoreBuilder builder) => builder.Cell<long>(WakeKey, "Nexa.Desktop.Settings");
}

internal sealed partial class SettingsPageController
{
    private long _platformWakeRevision;
    private void WakeOnPlatformCompletion(Task task)
    {
        _ = task.ContinueWith(_ =>
        {
            if (_disposed) return;
            try { _store.Publish(_store.Resolve(SettingsPresentationState.WakeKey), Interlocked.Increment(ref _platformWakeRevision)); }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
