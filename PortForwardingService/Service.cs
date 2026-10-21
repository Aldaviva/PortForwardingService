#nullable enable

using KoKo.Property;
using NLog;
using Plugins;
using PortForwardingService.Plugins;
using PortForwardingService.PrivateInternetAccess;
using PortForwardingService.qBittorrent;
using System.ServiceProcess;
using Unfucked.HTTP.Exceptions;

namespace PortForwardingService;

public sealed partial class Service: ServiceBase {

    private static readonly Logger LOGGER = LogManager.GetLogger(typeof(Service).FullName!);

    private readonly PiaForwardedPortMonitor                      piaForwardedPortMonitor = new();
    private readonly QbittorrentManager                           qBittorrentManager;
    private readonly IPluginManager<IPortForwardingServicePlugin> pluginManager = new PluginManager<IPortForwardingServicePlugin>("plugins", true);
    private readonly ConnectableProperty<ushort?>                 forwardedPort = new();

    public Service() {
        qBittorrentManager = new QbittorrentManager(forwardedPort);
        InitializeComponent();
    }

    protected override void OnStart(string[] args) {
        pluginManager.LoadAll();

        forwardedPort.PropertyChanged += async (_, eventArgs) => {
            try {
                LOGGER.Info("PIA forwarded port changed to {newPort}", eventArgs.NewValue?.ToString() ?? "null");

                ushort? qBittorrentListeningPort = await qBittorrentManager.getQbittorrentConfigurationListeningPort();

                if (eventArgs.NewValue is {} piaForwardedPort && piaForwardedPort != qBittorrentListeningPort) {
                    LOGGER.Debug("Changing qBittorrent listening port from {oldPort} to {newPort}", qBittorrentListeningPort, piaForwardedPort);
                    await qBittorrentManager.setQbittorrentListeningPort(piaForwardedPort);
                } else {
                    LOGGER.Debug("qBittorrent listening port was already set to {port}", eventArgs.NewValue);
                }

                foreach (IPortForwardingServicePlugin plugin in pluginManager.Plugins) {
                    plugin.OnForwardedPortChanged(eventArgs.NewValue, eventArgs.OldValue);
                }
            } catch (Exception e) when (e is not OutOfMemoryException) {
                LOGGER.Error(e, "Uncaught exception handling PIA forwarded port change");
            }
        };

        piaForwardedPortMonitor.listenForPiaPortForwardChanges();
        LOGGER.Info("Listening for forwarded port changes from PIA...");

        qBittorrentManager.listenForSocketErrors();
        LOGGER.Info("Listening for socket errors from qBittorrent...");

        bool qBittorrentSessionWasPausedBeforeReconnecting = false;
        piaForwardedPortMonitor.beforeReconnection += async (_, _) => {
            try {
                if (!(qBittorrentSessionWasPausedBeforeReconnecting = await qBittorrentManager.isSessionPaused())) {
                    await qBittorrentManager.setSessionPaused(true);
                    return PiaForwardedPortMonitor.PauseResult.SUCCESSFULLY_PAUSED;
                } else {
                    return PiaForwardedPortMonitor.PauseResult.ALREADY_PAUSED;
                }
            } catch (MissingMemberException) {
                return PiaForwardedPortMonitor.PauseResult.INCOMPATIBLE_VERSION;
            } catch (HttpException) {
                return PiaForwardedPortMonitor.PauseResult.INCOMPATIBLE_VERSION;
            }
        };

        piaForwardedPortMonitor.reconnected += async (_, _) => {
            if (!qBittorrentSessionWasPausedBeforeReconnecting) {
                await qBittorrentManager.setSessionPaused(false);
            }
        };
    }

    protected override void OnStop() {
        pluginManager.Dispose();
        piaForwardedPortMonitor.Dispose();
        qBittorrentManager.Dispose();
        LogManager.Shutdown();
    }

    internal void onStart(string[] args) => OnStart(args);

    internal void onStop() => OnStop();

}