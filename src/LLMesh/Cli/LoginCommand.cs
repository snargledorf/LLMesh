using System.Diagnostics;
using System.Text.Json;
using LLMesh.Config;
using LLMesh.Models.Dtos;
using LLMesh.Routing;
using LLMesh.Sidecar;
using Spectre.Console;
using Spectre.Console.Cli;

namespace LLMesh.Cli;

public sealed class LoginCommand(HttpClient httpClient, IAnsiConsole console) : AsyncCommand<LoginCommandSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        LoginCommandSettings settings,
        CancellationToken cancellationToken)
    {
        LLMeshConfig config = ConfigStore.Load(settings.ConfigPath);
        int gatewayPort = settings.GatewayPort ?? config.GatewayPort;
        string authUrl = $"http://127.0.0.1:{gatewayPort}/_llmesh/auth";
        string loginTriggerUrl = $"http://127.0.0.1:{gatewayPort}/_llmesh/login";

        bool firstAttempt = true;
        bool loginTriggered = false;
        bool bannerShown = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            AuthStatusDto? status;
            try
            {
                status = await FetchAuthStatusAsync(authUrl, cancellationToken);
            }
            catch (HttpRequestException) when (firstAttempt)
            {
                console.MarkupLine($"[red]Could not reach a running LLMesh instance at[/] [bold]http://127.0.0.1:{gatewayPort}[/][red].[/]");
                console.MarkupLine("Start LLMesh first using [bold]llmesh up[/], [bold]llmesh up --daemon[/], or [bold]llmesh service start[/].");
                return 1;
            }
            catch (HttpRequestException)
            {
                status = null;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                status = null;
            }

            firstAttempt = false;

            if (status != null)
            {
                if (string.Equals(status.SelfState, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    string identity = FormatIdentity(status);
                    if (!bannerShown)
                        console.MarkupLine($"[green]Already signed in to Tailscale[/]{identity}.");
                    else
                        console.MarkupLine($"[green]Tailscale connected[/]{identity}.");

                    return 0;
                }

                if (string.Equals(status.SelfState, "NeedsLogin", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(status.AuthUrl) && !loginTriggered)
                    {
                        loginTriggered = true;
                        await TryTriggerInteractiveLoginAsync(loginTriggerUrl, cancellationToken);
                    }
                    else if (!string.IsNullOrWhiteSpace(status.AuthUrl) && !bannerShown)
                    {
                        if (SidecarProcessManager.TryValidateTailscaleAuthUrl(status.AuthUrl, out Uri? validatedUri))
                        {
                            bannerShown = true;
                            PrintLoginBanner(console, validatedUri.AbsoluteUri);
                            if (!settings.NoBrowser)
                                TryOpenBrowser(validatedUri);
                        }
                    }
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        return 0;
    }

    private async Task<AuthStatusDto?> FetchAuthStatusAsync(string url, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(LLMeshHostBuilder.ActionHeader, "auth");

        using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
            return null;

        await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        return await JsonSerializer.DeserializeAsync<AuthStatusDto>(stream, cancellationToken: timeoutCts.Token);
    }

    private async Task TryTriggerInteractiveLoginAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add(LLMeshHostBuilder.ActionHeader, "login");

            using HttpResponseMessage _ = await httpClient.SendAsync(request, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Keep polling /_llmesh/auth; the sidecar may still generate an auth URL shortly.
        }
    }

    private static string FormatIdentity(AuthStatusDto status)
    {
        if (!string.IsNullOrWhiteSpace(status.SelfHostname) && !string.IsNullOrWhiteSpace(status.SelfTailscaleIp))
            return $" ([bold]{Markup.Escape(status.SelfHostname)}[/] / {Markup.Escape(status.SelfTailscaleIp)})";

        if (!string.IsNullOrWhiteSpace(status.SelfHostname))
            return $" ([bold]{Markup.Escape(status.SelfHostname)}[/])";

        return string.Empty;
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

    private static void TryOpenBrowser(Uri validatedUri)
    {
        try
        {
            var psi = new ProcessStartInfo(validatedUri.AbsoluteUri)
            {
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch (Exception)
        {
            // User can still open the printed URL manually.
        }
    }
}
