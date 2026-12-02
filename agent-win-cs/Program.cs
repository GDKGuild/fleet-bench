using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace FleetBench.Agent;

public static class Program
{
    private static readonly TimeSpan ConnectMinDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ConnectMaxDelay = TimeSpan.FromSeconds(30);

    public static async Task<int> Main()
    {
        AgentConfig config;
        try
        {
            config = AgentConfiguration.Load();
        }
        catch (FleetBenchAgentException error)
        {
            Console.Error.WriteLine($"Fleet Bench agent configuration error: {error.Message}");
            return 2;
        }

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);

        var identity = WmiInventory.Collect();
        var agent = new AgentSession(config, identity, httpClient);
        var delay = ConnectMinDelay;

        while (true)
        {
            try
            {
                await agent.RunOnceAsync();
                Console.Error.WriteLine("agent session ended; reconnecting");
                delay = ConnectMinDelay;
            }
            catch (FleetBenchAgentException error)
            {
                Console.Error.WriteLine($"warning: agent session failed: {error.Message}");
            }
            catch (WebSocketException error)
            {
                Console.Error.WriteLine($"warning: agent session failed: {error.Message}");
            }
            catch (HttpRequestException error)
            {
                Console.Error.WriteLine($"warning: agent session failed: {error.Message}");
            }
            catch (SocketException error)
            {
                Console.Error.WriteLine($"warning: agent session failed: {error.Message}");
            }
            catch (OperationCanceledException error)
            {
                Console.Error.WriteLine($"warning: agent session timed out: {error.Message}");
            }
            catch (UriFormatException error)
            {
                Console.Error.WriteLine($"warning: agent session failed: {error.Message}");
            }

            await Task.Delay(delay);
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, ConnectMaxDelay.TotalSeconds));
        }
    }
}
