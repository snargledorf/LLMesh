using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LLMesh.Config;
using LLMesh.Models;
using Spectre.Console;

namespace LLMesh.Sidecar;

public sealed partial class SidecarProcessManager(LLMeshConfig config, ILogger<SidecarProcessManager> logger)
    : IAsyncDisposable, IDisposable
{
    private Process? _process;
    private readonly object _authLock = new object();
    private string _capturedAuthUrl = string.Empty;

    [GeneratedRegex(@"https://login\.tailscale\.com/\S+", RegexOptions.Compiled)]
    private static partial Regex AuthUrlRegex();

    public string ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(config.SidecarPath) && File.Exists(config.SidecarPath))
            return Path.GetFullPath(config.SidecarPath);

        string exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "tsnet-proxy.exe" : "tsnet-proxy";

        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, exeName),
            Path.Combine(Directory.GetCurrentDirectory(), exeName),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "tsnet-proxy", exeName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tsnet-proxy", exeName))
        };

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string? fromPath = FindOnPath(exeName);
        if (fromPath != null)
            return fromPath;

        throw new FileNotFoundException(
            $"Could not locate '{exeName}'. Build it via src/tsnet-proxy/build-sidecar.ps1 or set 'sidecarPath' in config.json.");
    }

    public void Start()
    {
        if (_process != null && !_process.HasExited)
            return;

        string executablePath = ResolveExecutablePath();
        string stateDir = string.IsNullOrWhiteSpace(config.StateDir)
            ? ConfigStore.GetDefaultStateDirectory()
            : config.StateDir;

        Directory.CreateDirectory(stateDir);

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("--hostname");
        startInfo.ArgumentList.Add(config.Hostname);
        startInfo.ArgumentList.Add("--state-dir");
        startInfo.ArgumentList.Add(stateDir);
        startInfo.ArgumentList.Add("--target-port");
        startInfo.ArgumentList.Add(config.MeshPort.ToString());
        startInfo.ArgumentList.Add("--control-port");
        startInfo.ArgumentList.Add(config.ControlPort.ToString());

        if (!string.IsNullOrWhiteSpace(config.MeshTag))
        {
            startInfo.ArgumentList.Add("--mesh-tag");
            startInfo.ArgumentList.Add(config.MeshTag);
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        process.OutputDataReceived += OnOutputDataReceived;
        process.ErrorDataReceived += OnErrorDataReceived;

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start sidecar process '{executablePath}'.");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;

        logger.LogInformation("Started tsnet sidecar (PID {Pid}) from {Path}", process.Id, executablePath);
    }

    public async Task<SidecarStatus> WaitForReadyAsync(
        ISidecarClient client,
        bool openBrowser,
        IAnsiConsole? console,
        CancellationToken cancellationToken)
    {
        bool loginPromptShown = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            if (_process != null && _process.HasExited)
                throw new InvalidOperationException($"tsnet-proxy exited unexpectedly with code {_process.ExitCode}.");

            try
            {
                SidecarStatus status = await client.GetStatusAsync(cancellationToken);

                if (string.Equals(status.SelfState, "Running", StringComparison.OrdinalIgnoreCase))
                    return status;

                if (string.Equals(status.SelfState, "NeedsLogin", StringComparison.OrdinalIgnoreCase))
                {
                    string authUrl = string.IsNullOrWhiteSpace(status.AuthUrl) ? GetCapturedAuthUrl() : status.AuthUrl;
                    if (!string.IsNullOrWhiteSpace(authUrl) && !loginPromptShown)
                    {
                        loginPromptShown = true;
                        if (console != null)
                            PrintLoginBanner(console, authUrl);
                        else
                            logger.LogWarning("Tailscale authentication required. Open this URL in your browser to join the mesh: {AuthUrl}", authUrl);

                        if (openBrowser)
                            TryOpenBrowser(authUrl);
                    }
                }
            }
            catch (HttpRequestException)
            {
                // Sidecar control server is still starting up.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Transient startup timeout.
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new OperationCanceledException(cancellationToken);
    }

    public void Dispose()
    {
        Process? process = Interlocked.Exchange(ref _process, null);
        if (process == null)
            return;

        try
        {
            if (!process.HasExited)
            {
                logger.LogInformation("Stopping tsnet sidecar (PID {Pid})...", process.Id);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error while terminating tsnet sidecar.");
        }
        finally
        {
            process.OutputDataReceived -= OnOutputDataReceived;
            process.ErrorDataReceived -= OnErrorDataReceived;
            process.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data))
            return;

        CaptureAuthUrlIfPresent(e.Data);
        logger.LogDebug("[tsnet-proxy] {Line}", e.Data);
    }

    private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data))
            return;

        CaptureAuthUrlIfPresent(e.Data);
        logger.LogWarning("[tsnet-proxy] {Line}", e.Data);
    }

    private void CaptureAuthUrlIfPresent(string line)
    {
        Match match = AuthUrlRegex().Match(line);
        if (!match.Success)
            return;

        string url = match.Value.TrimEnd('.', ',', ';', ')');
        lock (_authLock)
            _capturedAuthUrl = url;
    }

    private string GetCapturedAuthUrl()
    {
        lock (_authLock)
            return _capturedAuthUrl;
    }

    private static void PrintLoginBanner(IAnsiConsole console, string authUrl)
    {
        string content =
            "Open this URL in your browser to join your LLMesh network:\n\n" +
            $"[bold cyan]{Markup.Escape(authUrl)}[/]\n\n" +
            "[dim]Waiting for login approval...[/]";

        var panel = new Panel(new Markup(content))
        {
            Header = new PanelHeader(" [yellow]Tailscale Authentication Required[/] "),
            Border = BoxBorder.Rounded,
            Padding = new Padding(2, 1)
        };

        console.WriteLine();
        console.Write(panel);
        console.WriteLine();
    }

    private void TryOpenBrowser(string authUrl)
    {
        try
        {
            var psi = new ProcessStartInfo(authUrl)
            {
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not launch default browser automatically.");
        }
    }

    private static string? FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
