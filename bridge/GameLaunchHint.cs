using System.Diagnostics;

namespace Soda.AssetQuickRead;

// A transient, owner-only hint for an active read. Do not persist the observation,
// infer a login or extend the deadline. Older pages ignore this optional field.
internal sealed class GameLaunchHint
{
    private bool? seen;
    private DateTimeOffset next;

    internal bool? Read(Progress progress, bool stopping, DateTimeOffset now, Func<bool>? detect = null)
    {
        if (stopping || progress.State != "capturing" || progress.ReadyAt is not { } ready ||
            now < ready || now >= ready.AddSeconds(180)) return null;
        if (next > now) return seen;
        next = now.AddSeconds(2);
        try { seen = (detect ?? GameInThisSession)(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            seen = null;
        }
        return seen;
    }

    private static bool GameInThisSession()
    {
        using var owner = Process.GetCurrentProcess();
        var sessionId = owner.SessionId;
        foreach (var name in Security.GameNames)
        {
            var games = Process.GetProcessesByName(name);
            try
            {
                if (games.Any(game => game.SessionId == sessionId)) return true;
            }
            finally { foreach (var game in games) game.Dispose(); }
        }
        return false;
    }
}
