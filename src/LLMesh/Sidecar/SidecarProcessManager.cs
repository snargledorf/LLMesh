using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using LLMesh.Config;
using LLMesh.Models;
using Spectre.Console;

namespace LLMesh.Sidecar;

public sealed partial class SidecarProcessManager(
    LLMeshConfig config,
    ILogger<SidecarProcessManager> logger,
    string? controlToken = null,
    string? inboundToken = null,
    Func<bool>? isPrivilegedAccountCheck = null)
    : IAsyncDisposable, IDisposable
{
    private Process? _process;
    private readonly object _authLock = new object();
    private readonly Func<bool> _isPrivilegedAccount = isPrivilegedAccountCheck ?? IsPrivilegedAccount;
    private string _capturedAuthUrl = string.Empty;

    [GeneratedRegex(@"https://login\.tailscale\.com/\S+", RegexOptions.Compiled)]
    private static partial Regex AuthUrlRegex();

    public static bool TryValidateTailscaleAuthUrl(string? candidate, [NotNullWhen(true)] out Uri? validatedUri)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out Uri? uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(uri.Host, "login.tailscale.com", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
            return false;

        if (!uri.AbsolutePath.StartsWith("/a/", StringComparison.Ordinal) || uri.AbsolutePath.Length <= 3)
            return false;

        validatedUri = uri;
        return true;
    }

    public string ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(config.SidecarPath))
        {
            string fullPath = Path.GetFullPath(config.SidecarPath);
            if (_isPrivilegedAccount() && !IsWithinProtectedDirectory(fullPath))
                throw new UnauthorizedAccessException(
                    $"Refusing to execute sidecarPath '{fullPath}' outside protected installation directories while running with elevated/system privileges.");

            if (File.Exists(fullPath))
                return fullPath;

            throw new FileNotFoundException($"Configured sidecarPath '{fullPath}' does not exist.");
        }

        string exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "tsnet-proxy.exe" : "tsnet-proxy";
        string bundledCandidate = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(bundledCandidate))
            return bundledCandidate;

#if DEBUG
        string devSidecarDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tsnet-proxy"));
        string devCandidate = Path.Combine(devSidecarDir, exeName);
        if (File.Exists(Path.Combine(devSidecarDir, "go.mod")) && File.Exists(devCandidate))
            return devCandidate;
#endif

        throw new FileNotFoundException(
            $"Could not locate '{exeName}' beside the LLMesh executable ({AppContext.BaseDirectory}). Build it via src/tsnet-proxy/build-sidecar.ps1 or set 'sidecarPath' in config.json.");
    }

    public void Start()
    {
        if (_process != null && !_process.HasExited)
            return;

        string executablePath = ResolveExecutablePath();
        string stateDir = string.IsNullOrWhiteSpace(config.StateDir)
            ? ConfigStore.GetDefaultStateDirectory()
            : config.StateDir;

        CreateRestrictedDirectory(stateDir);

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

        if (!string.IsNullOrEmpty(controlToken))
            startInfo.Environment["LLMESH_CONTROL_TOKEN"] = controlToken;

        if (!string.IsNullOrEmpty(inboundToken))
            startInfo.Environment["LLMESH_INBOUND_TOKEN"] = inboundToken;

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

    public async Task<bool> RunOneShotLogoutAsync(string stateDir, CancellationToken cancellationToken)
    {
        try
        {
            string executablePath = ResolveExecutablePath();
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
            startInfo.ArgumentList.Add("--logout");

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);

            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "One-shot sidecar logout did not complete.");
            return false;
        }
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
                    string rawAuthUrl = string.IsNullOrWhiteSpace(status.AuthUrl) ? GetCapturedAuthUrl() : status.AuthUrl;
                    if (!string.IsNullOrWhiteSpace(rawAuthUrl) && !loginPromptShown)
                    {
                        if (TryValidateTailscaleAuthUrl(rawAuthUrl, out Uri? validatedUri))
                        {
                            loginPromptShown = true;
                            string safeUrl = validatedUri.AbsoluteUri;
                            if (console != null)
                                PrintLoginBanner(console, safeUrl);
                            else
                                logger.LogWarning("Tailscale authentication required. Open this URL in your browser to join the mesh: {AuthUrl}", safeUrl);

                            if (openBrowser)
                                TryOpenBrowser(validatedUri);
                        }
                        else
                        {
                            logger.LogWarning("Ignoring invalid Tailscale authentication URL returned by sidecar.");
                        }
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

        string candidate = match.Value.TrimEnd('.', ',', ';', ')');
        if (!TryValidateTailscaleAuthUrl(candidate, out Uri? validatedUri))
            return;

        lock (_authLock)
            _capturedAuthUrl = validatedUri.AbsoluteUri;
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

    private void TryOpenBrowser(Uri validatedUri)
    {
        try
        {
            var psi = new ProcessStartInfo(validatedUri.AbsoluteUri)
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

    private static bool IsWithinProtectedDirectory(string fullPath)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (fullPath.StartsWith(baseDir, comparison))
            return true;

        if (OperatingSystem.IsWindows())
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                string pfPrefix = Path.GetFullPath(programFiles).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(pfPrefix, comparison))
                    return true;
            }
        }
        else
        {
            if (fullPath.StartsWith("/usr/", comparison) || fullPath.StartsWith("/opt/", comparison))
                return true;
        }

        return false;
    }

    private static bool IsPrivilegedAccount()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return identity.IsSystem || principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        return Environment.IsPrivilegedProcess;
    }

    private static void CreateRestrictedDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, mode);
    }
}
