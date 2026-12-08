namespace SE2Together.Session;

public enum HostLobbyPhase
{
    None = 0,
    CreatingSession = 1,
    WaitingForCode = 2,
    Ready = 3,
    DummyOrOffline = 4,
    Faulted = 5
}

/// <summary>
/// Immutable, generation-bound snapshot of the active multiplayer session's lobby and join code state.
/// Safe to read from UI threads without touching mutable engine objects.
/// </summary>
public sealed record HostLobbySnapshot(
    long SessionGeneration,
    SessionRole Role,
    HostLobbyPhase Phase,
    string SessionTypeName,
    bool IsLobby,
    bool HasValidSteamLobbyId,
    ulong SteamLobbyId,
    string? JoinCodeDisplay,
    string EffectiveVisibility,
    int MaxPlayers,
    string? StatusMessage)
{
    public static HostLobbySnapshot Empty { get; } = new(
        SessionGeneration: 0,
        Role: SessionRole.None,
        Phase: HostLobbyPhase.None,
        SessionTypeName: "none",
        IsLobby: false,
        HasValidSteamLobbyId: false,
        SteamLobbyId: 0,
        JoinCodeDisplay: null,
        EffectiveVisibility: "unknown",
        MaxPlayers: 0,
        StatusMessage: "Keine aktive Sitzung");
}
