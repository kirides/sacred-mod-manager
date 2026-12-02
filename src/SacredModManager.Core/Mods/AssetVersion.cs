using System.Text.RegularExpressions;

namespace SacredModManager.Core.Mods;

/// <summary>
/// The version a release archive carries in its name (<c>SacredGear-v0.22.0.zip</c>). An index can list a new version before its release is published;
/// the newest archive there is then is still the previous one, and the name is what tells.
/// </summary>
public static partial class AssetVersion
{
    /// <summary>
    /// The version in <paramref name="assetName"/> when it is older than <paramref name="listed"/>, else null. Only a name ending in <c>-v1.2.3.ext</c> counts,
    /// with as many parts as the listed version, so that other numbers in a name are not taken for it.
    /// </summary>
    public static string? Behind(string assetName, string listed)
    {
        Match m = NamePattern().Match(assetName);
        if (!m.Success)
        {
            return null;
        }

        string version = m.Groups["v"].Value;
        return version.Count(c => c == '.') == listed.Count(c => c == '.') && VersionCompare.IsNewer(listed, version) ? version : null;
    }

    /// <summary>As <see cref="Behind"/>, for the address of a GitHub release download; any other address says nothing about a version.</summary>
    public static string? BehindInDownload(string? url, string listed)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Host == "github.com" && u.AbsolutePath.Contains("/releases/download/", StringComparison.Ordinal)
            ? Behind(u.AbsolutePath[(u.AbsolutePath.LastIndexOf('/') + 1)..], listed)
            : null;

    [GeneratedRegex(@"-[vV](?<v>\d+(\.\d+){1,3})\.(zip|7z|rar)$")]
    private static partial Regex NamePattern();
}
