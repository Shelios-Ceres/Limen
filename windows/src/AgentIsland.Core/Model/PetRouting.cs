namespace AgentIsland.Model;

/// How the side drawer maps sessions to characters: by the model family actually
/// running in the session (default), or by the host agent app that owns the log.
public enum PetRoutingMode
{
    ByModel,
    ByHost,
}

public static class PetRouting
{
    public const string PreferenceKey = "PetRoutingMode";

    public static PetRoutingMode Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "host" => PetRoutingMode.ByHost,
        "byhost" => PetRoutingMode.ByHost,
        _ => PetRoutingMode.ByModel,
    };

    public static string RawValue(this PetRoutingMode mode) => mode switch
    {
        PetRoutingMode.ByHost => "host",
        _ => "model",
    };
}
