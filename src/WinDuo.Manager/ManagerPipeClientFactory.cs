using WinDuo.Core.Ipc;

namespace WinDuo.Manager;

/// <summary>
/// Creates the named-pipe IPC client used by <c>WinDuo.Manager</c> to communicate exclusively
/// with <c>WinDuo.Service</c> (no session logic lives in the UI layer; #13).
/// </summary>
public static class ManagerPipeClientFactory
{
    public static IWinDuoServiceClient Create(
        string pipeName = WinDuoIpcConstants.DefaultPipeName,
        IPipeEndpointProbe? endpointProbe = null) =>
        new WinDuoIpcClient(pipeName: pipeName, endpointProbe: endpointProbe);
}
