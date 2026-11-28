using System.Text.RegularExpressions;

namespace SacredModManager.Core.App;

/// <summary>The settings of a game file that are safe to publish, and the names of those that were left out.</summary>
public sealed record FilteredSettings(IReadOnlyList<string> Lines, IReadOnlyList<string> Omitted);

/// <summary>
/// Takes the personal data out of a settings file before it goes into a bug report (which is posted in public): CD keys, passwords, logins,
/// player and character names, IP addresses, host names and lobby/server addresses, e-mail addresses, and paths of a user's profile.
/// Works for the game's <c>Settings.cfg</c> (<c>KEY : value</c>) and for ini files (<c>[Section]</c>, <c>key=value</c>). When in doubt a setting is left out:
/// an entry is dropped when its name hints at personal data or when its value looks like it, whatever the name.
/// </summary>
public static partial class SettingsPrivacy
{
    // a part of the name that marks the value as personal (compared upper case)
    private static readonly string[] SensitiveNames =
    [
        "CDKEY", "CD_KEY", "KEY", "SERIAL", "LICENSE_KEY", "PASSWORD", "PASSWD", "PASSPHRASE", "LOGIN", "USER", "ACCOUNT", "PLAYER", "NICK", "NAME", "EMAIL", "MAIL",
        "ADDRESS", "ADDR", "HOST", "SERVER", "LOBBY", "SESSION", "TOKEN", "SECRET", "PROXY", "DOMAIN", "URL", "PATH", "FOLDER", "DIRECTORY", "COMPUTER", "MACHINE", "HWID", "GUID",
    ];

    // NETWORK_* entries are about who the player is and where they connect: only these harmless ones stay
    private static readonly HashSet<string> NetworkAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "NETWORK_PORT_LISTEN", "NETWORK_SPEEDSETTINGS", "NETWORK_CHARACTER",
    };

    // names that contain a word above by accident
    private static readonly HashSet<string> NameAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "KEYBOARD_LAYOUT", "SHOWKEYS", "HIDE_KEYS",
    };

    [GeneratedRegex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{0,4}(?![0-9A-Fa-f:])|(?<![\w:])(?:[0-9A-Fa-f]{1,4}:){0,7}:(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})(?![\w:])")]
    private static partial Regex Ipv6();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+)*\.(?:com|net|org|info|biz|io|de|eu|uk|us|ru|fr|nl|pl|cz|at|ch|it|es|se|no|dk|fi|tv|gg|me|xyz|online|cloud|local|lan|home)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex HostName();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+){2,}")]
    private static partial Regex DottedName();

    [GeneratedRegex(@"[A-Za-z]{2,10}://\S+|\S+@\S+\.\S+")]
    private static partial Regex UrlOrMail();

    [GeneratedRegex(@"\b[A-Z0-9]{4,}(?:-[A-Z0-9]{3,}){2,}\b")]
    private static partial Regex DashedKey();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?=[A-Z0-9]*\d)(?=[A-Z0-9]*[A-Z])[A-Z0-9]{16,}(?![A-Za-z0-9])")]
    private static partial Regex LongKey();

    [GeneratedRegex(@"[A-Za-z]:[\\/]|\\\\|/home/|/Users/|/root/|\\Users\\", RegexOptions.IgnoreCase)]
    private static partial Regex AbsolutePath();

    /// <summary>Does the name of a setting hint at personal data? (Section names are not passed in: only the key.)</summary>
    public static bool IsSensitiveName(string key)
    {
        string k = key.Trim();
        if (NameAllowed.Contains(k))
        {
            return false;
        }

        if (k.StartsWith("NETWORK_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("NET_", StringComparison.OrdinalIgnoreCase))
        {
            return !NetworkAllowed.Contains(k);
        }

        string upper = k.ToUpperInvariant();
        // ini keys are written in camel case ("LobbyHost"): look at the words as well, so that "Monkey" is not "KEY"
        string words = string.Concat(k.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(k[i - 1]) ? "_" + c : c.ToString())).ToUpperInvariant();
        foreach (string word in SensitiveNames)
        {
            if (word.Contains('_') ? upper.Contains(word, StringComparison.Ordinal) : HasWord(words, word) || HasWord(upper, word))
            {
                return true;
            }
        }

        return false;
    }

    // a word of the name: "NETWORK_LOBBYLOGIN" has LOBBY and LOGIN although the parts are not separated, so the long ones count as a part anywhere
    private static bool HasWord(string name, string word)
    {
        if (word.Length >= 5)
        {
            return name.Contains(word, StringComparison.Ordinal);
        }

        foreach (string part in name.Split(['_', '-', '.', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == word || part.EndsWith(word, StringComparison.Ordinal) && word is "KEY" or "NAME" or "USER" or "HOST" or "PATH" or "MAIL" or "ADDR" or "URL")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Does the value look like personal data (an address, a host name, a key, an e-mail address, a path of the user)?</summary>
    public static bool IsSensitiveValue(string value)
    {
        string v = value.Trim();
        if (v.Length == 0)
        {
            return false;
        }

        return Ipv4().IsMatch(v) || Ipv6().IsMatch(v) || HostName().IsMatch(v) || UrlOrMail().IsMatch(v) || DashedKey().IsMatch(v) || LongKey().IsMatch(v) || AbsolutePath().IsMatch(v)
            || DottedName().IsMatch(v) && !LooksLikeFileName(v);
    }

    private static bool LooksLikeFileName(string v) => v.IndexOfAny(['/', '\\', ' ']) < 0 && v.Count(c => c == '.') == 1;

    /// <summary>
    /// Filters the text of a settings file. Comments and empty lines are dropped; a section header is kept when one of its entries is kept.
    /// </summary>
    public static FilteredSettings Filter(string text)
    {
        var lines = new List<string>();
        var omitted = new List<string>();
        string? section = null;
        bool sectionWritten = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim('\r', ' ', '\t', '﻿');
            if (line.Length == 0 || line[0] is '#' or ';' || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (line[0] == '[' && line.EndsWith(']'))
            {
                section = line;
                sectionWritten = false;
                continue;
            }

            int sep = line.IndexOfAny(['=', ':']);
            if (sep <= 0)
            {
                // a line that is not "name = value": cannot tell what it is, so it stays out
                omitted.Add(Ellipsis(line));
                continue;
            }

            string key = line[..sep].Trim();
            string value = line[(sep + 1)..].Trim();
            if (IsSensitiveName(key) || IsSensitiveValue(value))
            {
                omitted.Add(section is null ? key : section + " " + key);
                continue;
            }

            if (section is not null && !sectionWritten)
            {
                lines.Add(section);
                sectionWritten = true;
            }

            lines.Add(line);
        }

        return new FilteredSettings(lines, omitted);
    }

    private static string Ellipsis(string s) => s.Length <= 24 ? "(a line without a name)" : "(a line without a name)";

    /// <summary>
    /// Makes a line of a log safe to publish: the <paramref name="literals"/> (paths, user and machine name) become the given replacements, and
    /// addresses, host names, e-mail addresses, URLs and key-like strings become placeholders.
    /// </summary>
    public static string RedactText(string text, IReadOnlyList<(string Secret, string Replacement)> literals)
    {
        string t = text;
        foreach ((string secret, string replacement) in literals.OrderByDescending(l => l.Secret.Length))
        {
            if (secret.Length >= 3)
            {
                t = t.Replace(secret, replacement, StringComparison.OrdinalIgnoreCase);
                t = t.Replace(secret.Replace('\\', '/'), replacement, StringComparison.OrdinalIgnoreCase);
            }
        }

        t = UrlOrMail().Replace(t, "<url>");
        t = DashedKey().Replace(t, "<key>");
        t = LongKey().Replace(t, "<key>");
        t = Ipv4().Replace(t, "<ip>");
        t = Ipv6().Replace(t, "<ip>");
        t = HostName().Replace(t, "<host>");
        return UserProfilePath().Replace(t, "$1<user>");
    }

    [GeneratedRegex(@"([A-Za-z]:[\\/]Users[\\/]|/home/|/Users/)[^\\/\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfilePath();
}
