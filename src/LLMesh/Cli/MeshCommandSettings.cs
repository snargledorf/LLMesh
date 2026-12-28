using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public class MeshCommandSettings : CommandSettings
{
    [CommandOption("--config <PATH>")]
    [Description("Path to a custom config.json file.")]
    public string? ConfigPath { get; init; }

    [CommandOption("--gateway-port <PORT>")]
    [Description("Override the local OpenAI-compatible gateway port (default: 11435).")]
    public int? GatewayPort { get; init; }

    public override ValidationResult Validate()
    {
        if (GatewayPort.HasValue && (GatewayPort.Value <= 0 || GatewayPort.Value > 65535))
            return ValidationResult.Error("Gateway port must be an integer between 1 and 65535.");

        return ValidationResult.Success();
    }
}

public sealed class InitCommandSettings : MeshCommandSettings
{
    [CommandOption("--hostname <NAME>")]
    [Description("Override the mesh node hostname in the starter config.")]
    public string? Hostname { get; init; }

    [CommandOption("--mesh-tag <TAG>")]
    [Description("Filter peers by Tailscale ACL tag (e.g. tag:llmesh).")]
    public string? MeshTag { get; init; }

    [CommandOption("--force")]
    [Description("Overwrite an existing config.json file.")]
    public bool Force { get; init; }
}

public sealed class UpCommandSettings : MeshCommandSettings
{
    [CommandOption("--hostname <NAME>")]
    [Description("Override the mesh node hostname.")]
    public string? Hostname { get; init; }

    [CommandOption("--mesh-tag <TAG>")]
    [Description("Filter peers by Tailscale ACL tag (e.g. tag:llmesh).")]
    public string? MeshTag { get; init; }

    [CommandOption("--no-browser")]
    [Description("Do not automatically open the browser for Tailscale login.")]
    public bool NoBrowser { get; init; }

    [CommandOption("--state-dir <PATH>")]
    [Description("Override the persistent tsnet state directory.")]
    public string? StateDir { get; init; }

    [CommandOption("--service")]
    [Description("Run in non-interactive background service mode (supports Windows SCM).")]
    public bool RunAsService { get; init; }

    [CommandOption("--log-file <PATH>")]
    [Description("Write logs to the specified file path.")]
    public string? LogFilePath { get; init; }

    [CommandOption("-d|--daemon")]
    [Description("Run LLMesh detached in the background as a user daemon without blocking the terminal.")]
    public bool Daemon { get; init; }

    [CommandOption("--pid-file <PATH>")]
    [Description("Write the running process ID to the specified file path.")]
    public string? PidFilePath { get; init; }
}

public sealed class LoginCommandSettings : MeshCommandSettings
{
    [CommandOption("--no-browser")]
    [Description("Print the Tailscale login URL without opening the default browser.")]
    public bool NoBrowser { get; init; }
}

public sealed class LogoutCommandSettings : MeshCommandSettings
{
    [CommandOption("--state-dir <PATH>")]
    [Description("Override the persistent tsnet state directory to sign out of.")]
    public string? StateDir { get; init; }

    [CommandOption("--service")]
    [Description("Sign out the system service's Tailscale state (%ProgramData%\\LLMesh\\tsnet or /var/lib/llmesh/tsnet).")]
    public bool Service { get; init; }

    [CommandOption("--local-only")]
    [Description("Clear local Tailscale state without contacting the Tailscale coordination server.")]
    public bool LocalOnly { get; init; }
}
