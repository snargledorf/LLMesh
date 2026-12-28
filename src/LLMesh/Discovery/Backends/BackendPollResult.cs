using LLMesh.Models;

namespace LLMesh.Discovery.Backends;

public sealed class BackendPollResult
{
    public bool Online { get; init; }
    public string Name { get; init; } = string.Empty;
    public List<BackendModel> Models { get; init; } = new List<BackendModel>();

    public static BackendPollResult Offline(string name)
    {
        return new BackendPollResult
        {
            Online = false,
            Name = name,
            Models = new List<BackendModel>()
        };
    }

    public static BackendPollResult Success(string name, List<BackendModel> models)
    {
        return new BackendPollResult
        {
            Online = true,
            Name = name,
            Models = models
        };
    }
}
