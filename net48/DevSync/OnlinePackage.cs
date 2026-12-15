using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Contra.DevSync
{
    /// <summary>genonline_zerohour@X.Y.Z.gpk: only the newest version is used, whatever else is around.</summary>
    internal static class OnlinePackage
    {
        private const string Prefix = "genonline_zerohour@";
        private const string Extension = ".gpk";

        internal static Version VersionOf(string name)
        {
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return null;
            string number = name.Substring(Prefix.Length, name.Length - Prefix.Length - Extension.Length);
            Version version;
            return Version.TryParse(number, out version) && version.Build >= 0 && number.All(c => c == '.' || (c >= '0' && c <= '9')) ? version : null;
        }

        internal static AssetFile Latest(IEnumerable<AssetFile> files)
        {
            return files.Where(f => VersionOf(f.Name) != null).OrderByDescending(f => VersionOf(f.Name)).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        }

        /// <summary>The same list without superseded packages.</summary>
        internal static List<AssetFile> KeepLatest(List<AssetFile> files)
        {
            var latest = Latest(files);
            return files.Where(f => f == latest || VersionOf(f.Name) == null).ToList();
        }

        internal static IEnumerable<string> OlderInstalled(string game, Version current)
        {
            if (current == null) return Enumerable.Empty<string>();
            return Directory.GetFiles(game, Prefix + "*" + Extension).Select(Path.GetFileName).Where(name => VersionOf(name) != null && VersionOf(name) < current);
        }
    }
}
