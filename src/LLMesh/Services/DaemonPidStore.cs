using System.Diagnostics;
using System.Text.Json;

namespace LLMesh.Services;

public sealed class PidRecord
{
    public int Pid { get; set; }
    public long StartTimeUtcTicks { get; set; }
    public string ProcessName { get; set; } = string.Empty;
}

public static class DaemonPidStore
{
    private static readonly long StartTimeToleranceTicks = TimeSpan.FromSeconds(5).Ticks;

    public static void WriteCurrentProcess(string pidFilePath)
    {
        using var current = Process.GetCurrentProcess();
        WriteRecord(pidFilePath, new PidRecord
        {
            Pid = current.Id,
            StartTimeUtcTicks = current.StartTime.ToUniversalTime().Ticks,
            ProcessName = current.ProcessName
        });
    }

    public static void WriteRecord(string pidFilePath, PidRecord record)
    {
        string fullPath = Path.GetFullPath(pidFilePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(record);
        File.WriteAllText(fullPath, json);
    }

    public static bool TryReadRunningProcess(string pidFilePath, out Process? process)
    {
        process = null;
        if (string.IsNullOrWhiteSpace(pidFilePath) || !File.Exists(pidFilePath))
            return false;

        PidRecord? record;
        try
        {
            string json = File.ReadAllText(pidFilePath);
            record = JsonSerializer.Deserialize<PidRecord>(json);
        }
        catch (Exception ex) when (ex is IOException || ex is JsonException)
        {
            return false;
        }

        if (record == null || record.Pid <= 0)
            return false;

        Process? candidate = null;
        try
        {
            candidate = Process.GetProcessById(record.Pid);
            if (candidate.HasExited)
            {
                candidate.Dispose();
                return false;
            }

            if (!string.IsNullOrWhiteSpace(record.ProcessName) &&
                !string.Equals(candidate.ProcessName, record.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                candidate.Dispose();
                return false;
            }

            if (record.StartTimeUtcTicks > 0)
            {
                long actualTicks = candidate.StartTime.ToUniversalTime().Ticks;
                if (Math.Abs(actualTicks - record.StartTimeUtcTicks) > StartTimeToleranceTicks)
                {
                    candidate.Dispose();
                    return false;
                }
            }

            process = candidate;
            return true;
        }
        catch (Exception)
        {
            candidate?.Dispose();
            return false;
        }
    }

    public static void DeleteIfOwnedByCurrentProcess(string pidFilePath)
    {
        if (string.IsNullOrWhiteSpace(pidFilePath) || !File.Exists(pidFilePath))
            return;

        try
        {
            string json = File.ReadAllText(pidFilePath);
            PidRecord? record = JsonSerializer.Deserialize<PidRecord>(json);
            if (record != null && record.Pid == Environment.ProcessId)
                File.Delete(pidFilePath);
        }
        catch (Exception ex) when (ex is IOException || ex is JsonException)
        {
            // Best-effort cleanup on shutdown.
        }
    }
}
