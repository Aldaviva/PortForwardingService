#nullable enable

using KoKo.Property;
using NLog;
using PortForwardingService.qBittorrent;
using System.Diagnostics;
using WindowsFirewallHelper;

namespace PortForwardingService.PrivateInternetAccess;

public sealed class PiaForwardedPortMonitor: IDisposable {

    private static readonly Logger LOGGER      = LogManager.GetLogger(typeof(PiaForwardedPortMonitor).FullName!);
    private static readonly string PIACTL_PATH = Environment.ExpandEnvironmentVariables(@"%programfiles%\Private Internet Access\piactl.exe");

    public Property<ushort?> forwardedPort => piaForwardedPort;
    private readonly StoredProperty<ushort?> piaForwardedPort = new();

    public event AsyncEventHandler<EventArgs, PauseResult>? beforeReconnection;
    public event EventHandler? reconnected;

    private readonly SemaphoreSlim stdoutReaderLock = new(1);

    private Process? piaMonitorProcess;

    private volatile bool isShutDown;

    public void listenForPiaPortForwardChanges() {
        Task.Run(() => {
            isShutDown = false;

            ProcessStartInfo startInfo = new(PIACTL_PATH) {
                Arguments              = "monitor portforward",
                RedirectStandardOutput = true,
                UseShellExecute        = false,
                CreateNoWindow         = true
            };

            piaMonitorProcess = Process.Start(startInfo);

            if (piaMonitorProcess == null) {
                throw new PrivateInternetAccessException.UnknownForwardedPort();
            }

            piaMonitorProcess.EnableRaisingEvents =  true;
            piaMonitorProcess.OutputDataReceived  += onPiaMonitorOutput;

            piaMonitorProcess.BeginOutputReadLine(); //required for OutputDataReceived events to be emitted

            piaMonitorProcess.Exited += (_, _) => {
                if (!isShutDown) {
                    listenForPiaPortForwardChanges();
                }
            };
        });
    }

    private void onPiaMonitorOutput(object sender, DataReceivedEventArgs args) {
        if (isShutDown) return;
        try {
            piaForwardedPort.Value = parseForwardedPort(args.Data);
        } catch (PrivateInternetAccessException.PortForwardingFailed) {
            LOGGER.Warn("PIA port forwarding failed, reconnecting PIA to try to fix it.");
            piaForwardedPort.Value = null;
            Task.Run(async () => await reconnectPia());
        } catch (PrivateInternetAccessException) {
            piaForwardedPort.Value = null;
        }
    }

    /// <exception cref="PrivateInternetAccessException"></exception>
    private static ushort parseForwardedPort(string rawValue) {
        LOGGER.Trace("Parsing forwarded port {raw}", rawValue);
        switch (rawValue) {
            case "Inactive":
            case "Attempting":
            case "Unavailable":
                throw new PrivateInternetAccessException.PortForwardingDisabled();
            case "Failed":
                throw new PrivateInternetAccessException.PortForwardingFailed();
            case "NULL":
                LOGGER.Warn("piactl reported forwarded port NULL because it is shutting down, this should have been ignored.");
                throw new PrivateInternetAccessException.UnknownForwardedPort();
            default:
                try {
                    return Convert.ToUInt16(rawValue);
                } catch (FormatException) {
                    throw new PrivateInternetAccessException.UnknownForwardedPort();
                } catch (OverflowException) {
                    throw new PrivateInternetAccessException.UnknownForwardedPort();
                }
        }
    }

    private async Task reconnectPia() {
        PauseResult pauseResult = await (beforeReconnection?.Invoke(this, EventArgs.Empty)).OrCompleteStruct(PauseResult.NOT_RUNNING);

        IFirewallRule? inboundRule  = null;
        IFirewallRule? outboundRule = null;
        if (pauseResult == PauseResult.INCOMPATIBLE_VERSION) {
            if (QbittorrentManager.findExecutableAbsoluteFilename() is not {} executableAbsoluteFilename) {
                LOGGER.Warn("Could not find qBittorrent installation, unable to create firewall rules during PIA reconnection");
                return;
            }

            const string           RULE_NAME = "Block qBittorrent while reconnecting PIA";
            const FirewallProfiles PROFILES  = FirewallProfiles.Domain | FirewallProfiles.Private | FirewallProfiles.Public;
            inboundRule            = FirewallManager.Instance.CreateApplicationRule(PROFILES, RULE_NAME, FirewallAction.Block, executableAbsoluteFilename);
            outboundRule           = FirewallManager.Instance.CreateApplicationRule(PROFILES, RULE_NAME, FirewallAction.Block, executableAbsoluteFilename);
            inboundRule.Direction  = FirewallDirection.Inbound;
            outboundRule.Direction = FirewallDirection.Outbound;
            FirewallManager.Instance.Rules.Add(inboundRule);
            FirewallManager.Instance.Rules.Add(outboundRule);
        }

        if (pauseResult is PauseResult.INCOMPATIBLE_VERSION or PauseResult.SUCCESSFULLY_PAUSED) {
            await Task.Delay(TimeSpan.FromSeconds(10));
        }

        if ((await Process.ExecFile(PIACTL_PATH, "connect")).ExitCode != 0) return;

        await Task.Delay(TimeSpan.FromSeconds(10));

        ProcessResult getPortForwardProcess = await Process.ExecFile(PIACTL_PATH, "get portforward");
        if (getPortForwardProcess.ExitCode != 0) return;
        try {
            parseForwardedPort(getPortForwardProcess.StdOut);
        } catch (PrivateInternetAccessException) {
            return;
        }

        if (inboundRule != null) {
            FirewallManager.Instance.Rules.Remove(inboundRule);
        }
        if (outboundRule != null) {
            FirewallManager.Instance.Rules.Remove(outboundRule);
        }

        reconnected?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() {
        isShutDown                            =  true;
        piaMonitorProcess?.OutputDataReceived -= onPiaMonitorOutput;
        piaMonitorProcess?.Kill();
        piaMonitorProcess?.Dispose();
        piaMonitorProcess = null;
        stdoutReaderLock.Dispose();
    }

    public enum PauseResult {

        SUCCESSFULLY_PAUSED, ALREADY_PAUSED, NOT_RUNNING, INCOMPATIBLE_VERSION

    }

}