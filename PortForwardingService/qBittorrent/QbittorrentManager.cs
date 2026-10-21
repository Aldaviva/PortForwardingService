#nullable enable

using KoKo.Property;
using Microsoft.Win32;
using NLog;
using PortForwardingService.qBittorrent.ListeningPortEditors;
using qBittorrent.Client;
using qBittorrent.Client.Data;
using System.Diagnostics;
using Unfucked.HTTP.Exceptions;

namespace PortForwardingService.qBittorrent;

public sealed class QbittorrentManager: IDisposable {

    private static readonly Logger   LOGGER                      = LogManager.GetLogger(typeof(QbittorrentManager).FullName!);
    private static readonly TimeSpan SOCKET_ERROR_CHECK_INTERVAL = TimeSpan.FromMinutes(3);

    private readonly qBittorrentClient                    qBittorrentClient                    = new qBittorrentApiClient();
    private readonly ConfigurationFileListeningPortEditor configurationFileListeningPortEditor = new();
    private readonly WebApiListeningPortEditor            webApiListeningPortEditor;
    private readonly ConnectableProperty<ushort?>         forwardedPort;

    private Timer? timer;

    public QbittorrentManager(ConnectableProperty<ushort?> forwardedPort) {
        this.forwardedPort        = forwardedPort;
        webApiListeningPortEditor = new WebApiListeningPortEditor(qBittorrentClient);
    }

    private ListeningPortEditor activeListeningPortEditor => isQbittorrentRunning()
        ? webApiListeningPortEditor
        : configurationFileListeningPortEditor;

    public Task<ushort?> getQbittorrentConfigurationListeningPort() => activeListeningPortEditor.getListeningPort();

    public async Task setQbittorrentListeningPort(ushort listeningPort) => await activeListeningPortEditor.setListeningPort(listeningPort);

    public static string? findExecutableAbsoluteFilename() {
        if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall\qBittorrent", "DisplayIcon", null) is not string displayIcon) return null;
        string filename = Path.GetFullPath(displayIcon.TrimEnd("1234567890".AsEnumerable()).TrimEnd('-').TrimEnd(',').Trim('"'));
        return File.Exists(filename) ? filename : null;
    }

    private static bool isQbittorrentRunning() {
        Process[] qBittorrentProcesses = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(findExecutableAbsoluteFilename()));
        foreach (Process process in qBittorrentProcesses) {
            process.Dispose();
        }

        bool isRunning = qBittorrentProcesses.Length > 0;
        LOGGER.Debug("qBittorrent is currently {running}", isRunning ? "running" : "not running");
        return isRunning;
    }

    public void listenForSocketErrors() {
        timer = new Timer(async void (_) => {
            if (isQbittorrentRunning()) {
                try {
                    TransferInfo transferInfo = await qBittorrentClient.getTransferInfo();

                    if (transferInfo.connectionStatus != TransferInfo.ConnectionStatus.CONNECTED && forwardedPort.Value is {} correctListeningPort) {
                        LOGGER.Info("qBittorrent connection state is {actual} instead of {expected}, which means it likely failed to listen on the given IP address and port.",
                            transferInfo.connectionStatus, TransferInfo.ConnectionStatus.CONNECTED);
                        ushort temporaryListeningPort = (ushort) (correctListeningPort < ushort.MaxValue ? correctListeningPort + 1 : correctListeningPort - 1);
                        LOGGER.Info("Setting qBittorrent listening port to {temp} and then to {real} in order to try to fix the socket listening error.", temporaryListeningPort, correctListeningPort);

                        await webApiListeningPortEditor.setListeningPort(temporaryListeningPort);
                        await Task.Delay(TimeSpan.FromSeconds(3));
                        await webApiListeningPortEditor.setListeningPort(correctListeningPort);
                    } else {
                        LOGGER.Debug("qBittorrent connection status is {status}, which does not indicate a socket error, ignoring.", transferInfo?.connectionStatus);
                    }
                } catch (HttpRequestException e) {
                    LOGGER.Warn(e, "Failed to check qBittorrent connection state due to error.");
                }
            } else {
                LOGGER.Debug("qBittorrent is not running, not checking for socket errors.");
            }
        }, null, SOCKET_ERROR_CHECK_INTERVAL, SOCKET_ERROR_CHECK_INTERVAL);
    }

    /// <exception cref="NotImplementedException"></exception>
    /// <exception cref="HttpException"></exception>
    public async Task<bool> isSessionPaused() => await qBittorrentClient.isSessionPaused();

    /// <exception cref="NotImplementedException"></exception>
    /// <exception cref="HttpException"></exception>
    public Task setSessionPaused(bool pause) => qBittorrentClient.setSessionPaused(pause);

    public void Dispose() {
        timer?.Dispose();
        qBittorrentClient.Dispose();
    }

}