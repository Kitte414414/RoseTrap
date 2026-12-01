using System.Diagnostics;
using RoseTrap.Core.Flags;
using RoseTrap.Core.Settings;

namespace RoseTrap.Core.Roblox;

public sealed record LaunchResult(RobloxInstall Install, ApplyResult? Flags, bool BasicSettingsWritten)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>Game preset that was applied for this launch, if any.</summary>
    public string? GamePreset { get; init; }
    public DateTime LaunchedAt { get; init; }
    public int? ProcessId { get; init; }
}

/// <summary>Install or update, apply settings, start the player. The whole "Launch" button.</summary>
public sealed class Launcher(Installer installer, AppPaths paths)
{
    // Roblox allows one client per user by holding this mutex; owning it first lets more clients start.
    const string RobloxSingletonMutex = "ROBLOX_singletonMutex";
    Mutex? _multiInstance;

    public ApplyResult ApplySettings(AppSettings s, RobloxInstall? install, out FlagPlan plan, long? placeId = null)
    {
        plan = FlagComposer.Compose(s, placeId);
        var targets = ClientSettingsFile.Targets(install?.Directory, s.Flags.WriteGlobalFile ? paths.GlobalClientSettings : null);
        var result = ClientSettingsFile.Apply(plan, targets);
        s.WrittenCustomFlags = s.CustomFlags.Where(c => c.Enabled).Select(c => c.Name).ToList();
        return result;
    }

    /// <summary>Places the mod files (skybox, cursor, sounds, font, mod folder) into a RoseTrap-owned install.</summary>
    public (Mods.ModApplyResult Result, IReadOnlyList<string> Warnings) ApplyMods(AppSettings s, RobloxInstall install)
    {
        if (install.Official) throw new InvalidOperationException("RoseTrap never modifies the official Roblox install.");
        Shaders.Skyboxes.MigrateLegacyBackup(install.Directory);
        var set = Mods.ModSet.Build(s, install.Directory, paths);
        return (Mods.ModApplier.Apply(install.Directory, set.Files), set.Warnings);
    }

    /// <summary>Overridable so tests don't depend on a real Roblox process.</summary>
    internal Func<bool> IsRobloxRunning { get; set; } = () =>
    {
        var procs = Process.GetProcessesByName("RobloxPlayerBeta");
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    };

    /// <summary>
    /// Writes gameplay settings chosen while Roblox was open. A Roblox window that is still open
    /// (multiple instances) rewrites the file when it closes, so they stay pending until none is.
    /// </summary>
    internal void ApplyPendingGameplay(AppSettings s, List<string> warnings)
    {
        if (s.Launcher.PendingGameplay is not { } pending) return;
        if (IsRobloxRunning())
        {
            warnings.Add("Gameplay settings will apply once every Roblox window is closed.");
            return;
        }
        try { if (GameplayStore.Write(paths.GlobalBasicSettings, pending)) s.Launcher.PendingGameplay = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            warnings.Add($"Gameplay settings weren't saved: {e.Message}");
        }
    }

    public async Task<LaunchResult> LaunchAsync(AppSettings s, string? link, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var install = await installer.EnsureLatestAsync(s.Launcher.Channel, progress, ct);

        progress?.Report(new("Applying settings", 1));
        // A settings file we can't write must not stop the game from starting: report it instead.
        var warnings = new List<string>();
        ApplyPendingGameplay(s, warnings);
        ApplyResult? flags = null;
        string? gamePreset = null;
        if (s.Flags.ApplyOnLaunch)
        {
            try
            {
                flags = ApplySettings(s, install, out var plan, link is null ? null : LaunchUri.PlaceId(link));
                gamePreset = plan.GamePreset;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Fast flags weren't saved: {e.Message}");
            }
        }

        bool gbs = false;
        try { gbs = GlobalBasicSettings.Apply(paths.GlobalBasicSettings, s.Graphics); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            warnings.Add($"FPS cap wasn't saved: {e.Message}");
        }

        try
        {
            if (!install.Official) warnings.AddRange(ApplyMods(s, install).Warnings);
            else if (Mods.ModSet.Build(s, install.Directory, paths).Files.Count > 0)
                warnings.Add("Mods and skyboxes need RoseTrap's own Roblox install (you're offline on the official one).");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Mods weren't applied: {e.Message}");
        }

        if (s.Launcher.MultiInstance && OperatingSystem.IsWindows())
            _multiInstance ??= new Mutex(initiallyOwned: true, RobloxSingletonMutex);

        progress?.Report(new("Starting Roblox", 1));
        var launchedAt = DateTime.UtcNow;
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = install.Executable,
            // No link means "open the app", the same as the desktop shortcut.
            Arguments = link is null ? "--app" : $"\"{link}\"",
            WorkingDirectory = install.Directory,
            UseShellExecute = false,
        });

        return new LaunchResult(install, flags, gbs)
        {
            Warnings = warnings, GamePreset = gamePreset, LaunchedAt = launchedAt, ProcessId = process?.Id,
        };
    }

    /// <summary>True while RoseTrap must stay open to keep multi-instance working.</summary>
    public bool HoldsMultiInstanceLock => _multiInstance is not null;
}
