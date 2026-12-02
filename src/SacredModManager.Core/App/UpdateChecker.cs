using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SacredModManager.Core.Index;
using SacredModManager.Core.Mods;

namespace SacredModManager.Core.App;

/// <summary>What kind of build is running.</summary>
public enum BuildKind
{
    /// <summary>Built from source (no version stamp): never asks for an update.</summary>
    Development,

    /// <summary>A nightly: <c>nightly-YYYYMMDD-sha7</c>.</summary>
    Nightly,

    /// <summary>A regular release: a version like <c>1.2.3</c>.</summary>
    Release,
}

/// <summary>The version stamp of the running build, as the nightly workflow (or a release build) sets it.</summary>
public sealed partial record BuildInfo(BuildKind Kind, string Version, string? Sha, DateOnly? Built)
{
    public static BuildInfo Parse(string? informationalVersion)
    {
        string text = (informationalVersion ?? string.Empty).Trim();
        int plus = text.IndexOf('+', StringComparison.Ordinal);
        if (plus > 0)
        {
            text = text[..plus];
        }

        Match n = NightlyPattern().Match(text);
        if (n.Success && DateOnly.TryParseExact(n.Groups["d"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly built))
        {
            return new BuildInfo(BuildKind.Nightly, text, n.Groups["sha"].Value.ToLowerInvariant(), built);
        }

        return ReleasePattern().IsMatch(text) ? new BuildInfo(BuildKind.Release, text.TrimStart('v', 'V'), null, null) : new BuildInfo(BuildKind.Development, text, null, null);
    }

    [GeneratedRegex(@"^nightly-(?<d>\d{8})-(?<sha>[0-9a-fA-F]{7,40})$")]
    private static partial Regex NightlyPattern();

    [GeneratedRegex(@"^[vV]?\d+(\.\d+){0,3}$")]
    private static partial Regex ReleasePattern();
}

/// <summary>A newer version of the manager.</summary>
public sealed record UpdateInfo(string Tag, string Title, Uri Url, DateTimeOffset? Published);

/// <summary>What the nightly (or release) workflow writes about its newest build, after publishing it.</summary>
public sealed class UpdateFile
{
    public string? Tag { get; set; }
    public string? Title { get; set; }
    public string? Url { get; set; }
    public DateTimeOffset? Published { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdateFile))]
internal sealed partial class UpdateJsonContext : JsonSerializerContext;

/// <summary>
/// Is there a newer version of the manager? Reads one small file from the repository's <c>update-info</c> branch over plain HTTPS (no GitHub API):
/// <c>nightly.json</c> for a nightly build, <c>release.json</c> for a release build. Nothing is downloaded, the player opens the release page.
/// </summary>
public sealed class UpdateChecker(IFetcher fetcher)
{
    public const string Repository = "kirides/sacred-mod-manager";

    private const long MaxBytes = 64 * 1024;

    public static Uri InfoUrl(string repository, BuildKind kind)
        => new("https://raw.githubusercontent.com/" + repository + "/update-info/" + (kind == BuildKind.Nightly ? "nightly" : "release") + ".json");

    /// <summary>The newer version, or null (up to date, a development build, or nothing found).</summary>
    public async Task<UpdateInfo?> CheckAsync(BuildInfo current, string repository, CancellationToken ct)
    {
        if (current.Kind == BuildKind.Development)
        {
            return null;
        }

        byte[] bytes = await fetcher.GetBytesAsync(InfoUrl(repository, current.Kind), MaxBytes, ct).ConfigureAwait(false);
        UpdateFile? info;
        try
        {
            info = JsonSerializer.Deserialize(bytes, UpdateJsonContext.Default.UpdateFile);
        }
        catch (JsonException)
        {
            return null;
        }

        if (info?.Tag is not { Length: > 0 } tag || !Uri.TryCreate(info.Url, UriKind.Absolute, out Uri? url) || url.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        bool newer = current.Kind == BuildKind.Nightly
            ? tag.StartsWith("nightly-", StringComparison.OrdinalIgnoreCase) && IsNewerNightly(current, tag, info.Published)
            : VersionCompare.IsNewer(tag.TrimStart('v', 'V'), current.Version);
        return newer ? new UpdateInfo(tag, string.IsNullOrWhiteSpace(info.Title) ? tag : info.Title, url, info.Published) : null;
    }

    private static bool IsNewerNightly(BuildInfo current, string tag, DateTimeOffset? published)
    {
        string sha = tag["nightly-".Length..].ToLowerInvariant();
        if (current.Sha!.StartsWith(sha, StringComparison.Ordinal) || sha.StartsWith(current.Sha, StringComparison.Ordinal))
        {
            return false; // this very build
        }

        // a release that is older than this build (this one is newer than the newest nightly: a local or failed build) is not an update
        return published is not { } p || current.Built is not { } built || DateOnly.FromDateTime(p.UtcDateTime) >= built;
    }
}
