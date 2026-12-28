using System.Security;
using System.Text;

namespace LLMesh.Services;

public static class ServiceCommandLineBuilder
{
    public static (string Executable, string? PrefixArg) ResolveHostProcess()
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            throw new InvalidOperationException("Could not determine the current executable path.");

        string fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string assemblyLocation = typeof(Program).Assembly.Location;
            if (string.IsNullOrWhiteSpace(assemblyLocation))
                throw new InvalidOperationException("Could not determine the LLMesh assembly path.");

            return (processPath, assemblyLocation);
        }

        return (processPath, null);
    }

    public static string BuildUpArguments(ServiceOptions options)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.HostArgumentsPrefix))
            parts.Add(QuoteArgument(options.HostArgumentsPrefix));

        parts.Add("up");
        parts.Add("--no-browser");
        parts.Add("--service");

        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            parts.Add("--config");
            parts.Add(QuoteArgument(options.ConfigPath));
        }

        if (!string.IsNullOrWhiteSpace(options.StateDir))
        {
            parts.Add("--state-dir");
            parts.Add(QuoteArgument(options.StateDir));
        }

        if (!string.IsNullOrWhiteSpace(options.LogFilePath))
        {
            parts.Add("--log-file");
            parts.Add(QuoteArgument(options.LogFilePath));
        }

        if (!string.IsNullOrWhiteSpace(options.Hostname))
        {
            parts.Add("--hostname");
            parts.Add(QuoteArgument(options.Hostname));
        }

        if (options.GatewayPort.HasValue)
        {
            parts.Add("--gateway-port");
            parts.Add(options.GatewayPort.Value.ToString());
        }

        if (!string.IsNullOrWhiteSpace(options.MeshTag))
        {
            parts.Add("--mesh-tag");
            parts.Add(QuoteArgument(options.MeshTag));
        }

        return string.Join(' ', parts);
    }

    public static string BuildWindowsScmBinPath(ServiceOptions options)
    {
        string arguments = BuildUpArguments(options);
        return $"{QuoteArgument(options.ExecutablePath)} {arguments}";
    }

    public static string BuildWindowsScheduledTaskXml(ServiceOptions options)
    {
        string command = EscapeXml(options.ExecutablePath);
        string arguments = EscapeXml(BuildUpArguments(options));
        string workingDir = EscapeXml(Path.GetDirectoryName(options.ExecutablePath) ?? AppContext.BaseDirectory);
        string description = EscapeXml($"LLMesh local LLM mesh node ({options.ServiceName})");

        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
        builder.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
        builder.AppendLine("  <RegistrationInfo>");
        builder.AppendLine($"    <Description>{description}</Description>");
        builder.AppendLine("  </RegistrationInfo>");
        builder.AppendLine("  <Triggers>");
        builder.AppendLine("    <LogonTrigger>");
        builder.AppendLine("      <Enabled>true</Enabled>");
        builder.AppendLine("    </LogonTrigger>");
        builder.AppendLine("  </Triggers>");
        builder.AppendLine("  <Principals>");
        builder.AppendLine("    <Principal id=\"Author\">");
        builder.AppendLine("      <LogonType>InteractiveToken</LogonType>");
        builder.AppendLine("      <RunLevel>LeastPrivilege</RunLevel>");
        builder.AppendLine("    </Principal>");
        builder.AppendLine("  </Principals>");
        builder.AppendLine("  <Settings>");
        builder.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
        builder.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
        builder.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
        builder.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
        builder.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
        builder.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
        builder.AppendLine("    <Hidden>true</Hidden>");
        builder.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
        builder.AppendLine("    <RestartOnFailure>");
        builder.AppendLine("      <Interval>PT1M</Interval>");
        builder.AppendLine("      <Count>999</Count>");
        builder.AppendLine("    </RestartOnFailure>");
        builder.AppendLine("  </Settings>");
        builder.AppendLine("  <Actions Context=\"Author\">");
        builder.AppendLine("    <Exec>");
        builder.AppendLine($"      <Command>{command}</Command>");
        builder.AppendLine($"      <Arguments>{arguments}</Arguments>");
        builder.AppendLine($"      <WorkingDirectory>{workingDir}</WorkingDirectory>");
        builder.AppendLine("    </Exec>");
        builder.AppendLine("  </Actions>");
        builder.AppendLine("</Task>");
        return builder.ToString();
    }

    public static string BuildSystemdUnitFile(ServiceOptions options)
    {
        string workingDir = Path.GetDirectoryName(options.ExecutablePath) ?? AppContext.BaseDirectory;
        string execStart = $"{QuoteArgument(options.ExecutablePath)} {BuildUpArguments(options)}";
        string wantedBy = options.Scope == ServiceScope.System ? "multi-user.target" : "default.target";

        var builder = new StringBuilder();
        builder.AppendLine("[Unit]");
        builder.AppendLine($"Description=LLMesh Local LLM Mesh ({options.ServiceName})");
        builder.AppendLine("After=network-online.target");
        builder.AppendLine("Wants=network-online.target");
        builder.AppendLine();
        builder.AppendLine("[Service]");
        builder.AppendLine("Type=simple");
        builder.AppendLine($"WorkingDirectory={workingDir}");
        builder.AppendLine($"ExecStart={execStart}");
        builder.AppendLine("Restart=on-failure");
        builder.AppendLine("RestartSec=10");
        builder.AppendLine();
        builder.AppendLine("[Install]");
        builder.AppendLine($"WantedBy={wantedBy}");
        return builder.ToString();
    }

    private static string QuoteArgument(string value)
    {
        string trimmed = value.TrimEnd('\\');
        if (value.Length > 0 && trimmed.Length != value.Length)
            value = trimmed;

        return $"\"{value}\"";
    }

    private static string EscapeXml(string value)
    {
        return SecurityElement.Escape(value) ?? string.Empty;
    }
}
