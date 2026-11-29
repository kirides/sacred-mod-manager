namespace SacredModManager.Core.Mods;

/// <summary>
/// The <c>incompatible</c> lists of mods (mod.lua and the index): ids of mods that must not be on together with one. The conflict counts both ways:
/// when A lists B, then B is incompatible with A even if B says nothing.
/// </summary>
public static class Incompatibility
{
    /// <summary>
    /// The ids among <paramref name="others"/> that conflict with <paramref name="id"/>: those <paramref name="mine"/> lists, and those whose own list names <paramref name="id"/>.
    /// The mod itself is never in the result; the order of <paramref name="others"/> is kept.
    /// </summary>
    public static List<string> With(string id, IEnumerable<string> mine, IEnumerable<(string Id, IEnumerable<string> Incompatible)> others)
    {
        var mineSet = new HashSet<string>(mine, StringComparer.Ordinal);
        var found = new List<string>();
        foreach ((string otherId, IEnumerable<string> theirs) in others)
        {
            if (otherId != id && !found.Contains(otherId) && (mineSet.Contains(otherId) || theirs.Contains(id, StringComparer.Ordinal)))
            {
                found.Add(otherId);
            }
        }

        return found;
    }
}
