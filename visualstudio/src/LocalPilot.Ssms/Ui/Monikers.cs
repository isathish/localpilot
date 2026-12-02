using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace LocalPilot.Ssms.Ui;

/// <summary>
/// A <see cref="KnownMonikers"/> image by name ("StatusOK"), for icons the shared view-model logic names as text
/// (welcome suggestions, Settings sections). An unknown name gets the information icon.
/// </summary>
internal static class Monikers
{
    private static readonly ConcurrentDictionary<string, ImageMoniker> Cache = new(StringComparer.Ordinal);

    public static ImageMoniker Get(string name) => Cache.GetOrAdd(name, n =>
        typeof(KnownMonikers).GetProperty(n, BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is ImageMoniker m ? m : KnownMonikers.StatusInformation);
}
