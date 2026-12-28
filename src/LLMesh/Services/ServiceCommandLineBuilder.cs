using System.Text;
using LLMesh.Config;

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

    public static IReadOnlyList<string> BuildUpArgumentList(ServiceOptions options)
    {
        var args = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.HostArgumentsPrefix))
            args.Add(options.HostArgumentsPrefix);

        args.Add("up");
        args.Add("--no-browser");
        args.Add("--service");

        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            args.Add("--config");
            args.Add(options.ConfigPath);
        }

        if (!string.IsNullOrWhiteSpace(options.StateDir))
        {
            args.Add("--state-dir");
            args.Add(options.StateDir);
        }

        if (!string.IsNullOrWhiteSpace(options.LogFilePath))
        {
            args.Add("--log-file");
            args.Add(options.LogFilePath);
        }

        if (!string.IsNullOrWhiteSpace(options.Hostname))
        {
            args.Add("--hostname");
            args.Add(options.Hostname);
        }

        if (options.GatewayPort.HasValue)
        {
            args.Add("--gateway-port");
            args.Add(options.GatewayPort.Value.ToString());
        }

        if (!string.IsNullOrWhiteSpace(options.MeshTag))
        {
            args.Add("--mesh-tag");
            args.Add(options.MeshTag);
        }

        return args;
    }

    public static string BuildUpArguments(ServiceOptions options)
    {
        IReadOnlyList<string> rawArgs = BuildUpArgumentList(options);
        var formatted = new List<string>(rawArgs.Count);

        foreach (string arg in rawArgs)
        {
            if (arg == "up" || arg == "--no-browser" || arg == "--service" || arg.StartsWith("--", StringComparison.Ordinal) || arg.All(char.IsAsciiDigit))
                formatted.Add(arg);
            else
                formatted.Add(QuoteArgument(arg));
        }

        return string.Join(' ', formatted);
    }

    public static string BuildWindowsScmBinPath(ServiceOptions options)
    {
        string arguments = BuildUpArguments(options);
        return $"{QuoteArgument(options.ExecutablePath)} {arguments}";
    }

    public static string BuildSystemdUnitFile(ServiceOptions options)
    {
        string workingDir = Path.GetDirectoryName(options.ExecutablePath) ?? AppContext.BaseDirectory;
        string execStart = $"{QuoteArgument(options.ExecutablePath)} {BuildUpArguments(options)}";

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
        builder.AppendLine("WantedBy=multi-user.target");
        return builder.ToString();
    }

    public static int ResolveGatewayPort(string? commandLine, string? fallbackConfigPath = null)
    {
        List<string> tokens = TokenizeCommandLine(commandLine);
        string? configPath = fallbackConfigPath;

        for (int i = 0; i < tokens.Count - 1; i++)
        {
            if (string.Equals(tokens[i], "--gateway-port", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(tokens[i + 1], out int parsedPort) &&
                parsedPort > 0 &&
                parsedPort <= 65535)
                return parsedPort;

            if (string.Equals(tokens[i], "--config", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(tokens[i + 1]))
                configPath = tokens[i + 1];
        }

        if (!string.IsNullOrWhiteSpace(configPath))
        {
            try
            {
                if (File.Exists(configPath))
                    return ConfigStore.Load(configPath).GatewayPort;
            }
            catch (Exception)
            {
                // May be inaccessible without elevation or malformed; fall back to default port.
            }
        }

        return new LLMeshConfig().GatewayPort;
    }

    private static List<string> TokenizeCommandLine(string? commandLine)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine))
            return tokens;

        var current = new StringBuilder();
        bool inQuotes = false;

        foreach (char ch in commandLine)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }

    private static string QuoteArgument(string value)
    {
        string trimmed = value.TrimEnd('\\');
        if (value.Length > 0 && trimmed.Length != value.Length)
            value = trimmed;

        return $"\"{value}\"";
    }
}
