using System;
using System.Collections.Generic;
using System.Threading;

namespace Portly.Tools
{
    /// <summary>
    /// Extracts a zip that came from anywhere. Installer.ExtractZip is for packages whose hash was checked; this one refuses
    /// the whole file when an entry points outside, never creates links and stops when an entry is larger than it says.
    /// </summary>
    public static class SafeZip
    {
        public class Entry
        {
            /// <summary>Path in the zip with '/'; folders are left out.</summary>
            public string Name;
            public long Size;
            public bool IsLink;
        }

        /// <summary>All file entries. Throws with a translated message when the zip is damaged or has an unsafe path.</summary>
        public static List<Entry> List(string zip, CancellationToken ct) { throw new NotImplementedException(); }

        /// <summary>The text of a small entry (settings files), or null when it is missing or longer than maxBytes.</summary>
        public static byte[] Read(string zip, string entry, int maxBytes) { throw new NotImplementedException(); }

        /// <summary>Extracts everything below root ("" = all) into dest, which must be empty. Left out entries are added to skipped.</summary>
        public static void Extract(string zip, string root, string dest, List<string> skipped, Action<long> bytesDone, CancellationToken ct) { throw new NotImplementedException(); }

        /// <summary>One entry as a file.</summary>
        public static void ExtractFile(string zip, string entry, string destFile, Action<long> bytesDone, CancellationToken ct) { throw new NotImplementedException(); }
    }
}
