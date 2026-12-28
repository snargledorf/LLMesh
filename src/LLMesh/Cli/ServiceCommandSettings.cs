using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public class ServiceBaseSettings : CommandSettings
{
    [CommandOption("--system")]
    [Description("Manage a system-wide service (Windows Service / system systemd unit; requires elevated privileges).")]
    public bool System { get; init; }

    [CommandOption("--name <NAME>")]
    [Description("Service or scheduled task name (default: LLMesh).")]
    public string ServiceName { get; init; } = "LLMesh";
}

public sealed class ServiceInstallSettings : ServiceBaseSettings
{
    [CommandOption("--config <PATH>")]
    [Description("Path to a custom config.json file.")]
    public string? ConfigPath { get; init; }

    [CommandOption("--state-dir <PATH>")]
    [Description("Override the persistent tsnet state directory.")]
    public string? StateDir { get; init; }

    [CommandOption("--hostname <NAME>")]
    [Description("Override the mesh node hostname.")]
    public string? Hostname { get; init; }

    [CommandOption("--gateway-port <PORT>")]
    [Description("Override the local OpenAI-compatible gateway port (default: 11435).")]
    public int? GatewayPort { get; init; }

    [CommandOption("--mesh-tag <TAG>")]
    [Description("Filter peers by Tailscale ACL tag (e.g. tag:llmesh).")]
    public string? MeshTag { get; init; }

    [CommandOption("--no-start")]
    [Description("Install the service without starting it immediately.")]
    public bool NoStart { get; init; }

    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(ServiceName))
            return ValidationResult.Error("Service name cannot be empty.");

        if (GatewayPort.HasValue && (GatewayPort.Value <= 0 || GatewayPort.Value > 65535))
            return ValidationResult.Error("Gateway port must be an integer between 1 and 65535.");

        return ValidationResult.Success();
    }
}
