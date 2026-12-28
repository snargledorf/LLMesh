namespace LLMesh.Services;

public static class ServiceManagerFactory
{
    public static IServiceManager Create(IProcessRunner processRunner)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsServiceManager(processRunner);

        if (OperatingSystem.IsLinux())
            return new LinuxSystemdServiceManager(processRunner);

        throw new PlatformNotSupportedException("Background service installation is currently supported on Windows and Linux.");
    }
}
