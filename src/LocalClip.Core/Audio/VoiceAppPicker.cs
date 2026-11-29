namespace LocalClip.Core.Audio;

/// <summary>
/// Picks a running voice-chat app for the Voice track of an automatic game
/// session, so switching to Separated audio does not drop friends' voices.
/// Pure: the caller supplies the running processes and resolves the identity.
/// </summary>
public static class VoiceAppPicker
{
    private static readonly HashSet<string> VoiceApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord.exe", "DiscordPTB.exe", "DiscordCanary.exe",
        "ts3client_win64.exe", "TeamSpeak.exe",
        "mumble.exe", "Guilded.exe", "Element.exe", "slack.exe",
    };

    public static bool IsVoiceApp(string exe) => VoiceApps.Contains(Path.GetFileName((exe ?? "").Replace('\\', '/')));

    /// <summary>The first running voice app that is not the game, or null.</summary>
    public static (string Exe, int Pid)? Pick(IEnumerable<(string exe, int pid)> running, int gamePid)
    {
        foreach (var (exe, pid) in running)
            if (pid > 0 && pid != gamePid && IsVoiceApp(exe)) return (exe, pid);
        return null;
    }

    /// <summary>
    /// As <see cref="Pick(IEnumerable{ValueTuple{string,int}}, int)"/>, but prefers the root of a
    /// multi-process app (Discord runs several Discord.exe), because Voice capture
    /// records the chosen process and its children. A process whose parent is a
    /// running voice app of the same exe is skipped while its root is available.
    /// </summary>
    public static (string Exe, int Pid)? Pick(IReadOnlyList<(string exe, int pid, int parentPid)> running, int gamePid)
    {
        var byPid = running.Where(process => process.pid > 0).GroupBy(process => process.pid)
            .ToDictionary(group => group.Key, group => group.First().exe);
        var roots = running.Where(process => !(byPid.TryGetValue(process.parentPid, out string? parent) &&
            process.parentPid != process.pid && string.Equals(parent, process.exe, StringComparison.OrdinalIgnoreCase)));
        return Pick(roots.Select(process => (process.exe, process.pid)), gamePid) ??
            Pick(running.Select(process => (process.exe, process.pid)), gamePid);
    }

    /// <summary>
    /// The Voice identity for an automatic game session. A saved Voice source is
    /// kept while it is the live process, rebound to a running process of the
    /// same executable, or (in Separated mode, where the user chose it) kept as
    /// is. Otherwise the first running voice app with a readable, complete
    /// identity is picked. Never the game's process.
    /// </summary>
    public static AudioProcessIdentity? Resolve(AudioProcessIdentity? saved, bool separated,
        IReadOnlyList<(string exe, int pid, int parentPid)> running, int gamePid, Func<int, string, AudioProcessIdentity?> read)
    {
        if (saved != null)
        {
            if (saved.ProcessId != gamePid && read((int)saved.ProcessId, saved.DisplayName) is { } live && Same(live, saved))
                return saved;
            string savedExe = Path.GetFileName(saved.ExecutablePath.Replace('\\', '/'));
            var sameExe = running.Where(process => process.pid != gamePid &&
                string.Equals(process.exe, savedExe, StringComparison.OrdinalIgnoreCase)).ToList();
            while (Pick(sameExe, gamePid) is { } match)
            {
                if (read(match.Pid, saved.DisplayName) is { } rebound &&
                    string.Equals(rebound.ExecutablePath, saved.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    return rebound;
                sameExe.RemoveAll(process => process.pid == match.Pid);
            }
            if (separated) return saved;
        }
        var candidates = running.Where(process => process.pid != gamePid && IsVoiceApp(process.exe)).ToList();
        while (Pick(candidates, gamePid) is { } choice)
        {
            if (read(choice.Pid, Path.GetFileNameWithoutExtension(choice.Exe)) is { IsComplete: true } identity &&
                identity.ProcessId != gamePid)
                return identity;
            candidates.RemoveAll(process => process.pid == choice.Pid);
        }
        return null;
    }

    private static bool Same(AudioProcessIdentity a, AudioProcessIdentity b) =>
        a.ProcessId == b.ProcessId && a.CreationTime == b.CreationTime &&
        string.Equals(a.ExecutablePath, b.ExecutablePath, StringComparison.OrdinalIgnoreCase);
}
