using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <summary>
/// Remembers that the user wants to hear about one version later. It only keeps the update
/// window from opening by itself, and a newer version is announced right away.
/// </summary>
public static class UpdateReminder
{
    public static readonly TimeSpan Delay = TimeSpan.FromHours(24);

    public static void Snooze(AppSettings settings, ReleaseVersion version, DateTimeOffset now)
    {
        settings.SnoozedUpdateVersion = version.ToString();
        settings.SnoozedUpdateUntil = now + Delay;
    }

    public static bool IsSnoozed(AppSettings settings, ReleaseVersion version, DateTimeOffset now) =>
        string.Equals(settings.SnoozedUpdateVersion, version.ToString(), StringComparison.Ordinal) &&
        settings.SnoozedUpdateUntil is { } until && until > now &&
        // A clock that was wrong when it was saved must not silence the version for longer.
        until - now <= Delay;
}
