using System;
using System.Reflection;
using Keen.VRage.Core.Services.GameSessions;
using Steamworks;

namespace SE2Together.Session;

/// <summary>
/// Type-checked adapter for extracting Steam LobbyId from Keen.VRage.Steam LobbyBasedSession
/// (walking base types) and opening the Steam friend invite overlay.
/// </summary>
public static class SteamInviteAdapter
{
    public static bool TryExtractSteamLobbyId(
        IGameSession session,
        out ulong steamLobbyId,
        out string sessionTypeName)
    {
        steamLobbyId = 0;
        sessionTypeName = session?.GetType().Name ?? "null";
        if (session is null)
        {
            return false;
        }

        Type? current = session.GetType();
        while (current is not null && current != typeof(object))
        {
            PropertyInfo? prop = current.GetProperty(
                "LobbyId",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

            if (prop is not null && prop.PropertyType == typeof(CSteamID))
            {
                if (prop.GetValue(session) is CSteamID id && id.IsValid() && id.m_SteamID != 0)
                {
                    steamLobbyId = id.m_SteamID;
                    return true;
                }
                return false;
            }

            current = current.BaseType;
        }

        return false;
    }

    public static bool TryOpenInviteOverlay(ulong steamLobbyId, out string statusMessage)
    {
        if (steamLobbyId == 0)
        {
            statusMessage = "Keine gültige Steam-Lobby-ID vorhanden.";
            return false;
        }

        try
        {
            if (!SteamAPI.IsSteamRunning())
            {
                statusMessage = "Steam ist nicht aktiv; Overlay-Einladung nicht verfügbar.";
                return false;
            }

            if (!SteamUtils.IsOverlayEnabled())
            {
                statusMessage = "Steam-Overlay ist deaktiviert. Bitte stattdessen den Beitrittscode weitergeben.";
                return false;
            }

            CSteamID id = new(steamLobbyId);
            if (!id.IsValid())
            {
                statusMessage = "Ungültige Steam-Lobby-ID.";
                return false;
            }

            SteamFriends.ActivateGameOverlayInviteDialog(id);
            statusMessage = "Steam-Einladungsdialog geöffnet.";
            return true;
        }
        catch (Exception ex)
        {
            statusMessage = $"Steam-Einladung fehlgeschlagen: {ex.Message}";
            return false;
        }
    }
}
