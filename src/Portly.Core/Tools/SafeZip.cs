using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Portly.Config;
using Portly.Core;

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

        internal const int MaxEntries = 1000000;

        /// <summary>All file entries. Throws with a translated message when the zip is damaged or has an unsafe path.</summary>
        public static List<Entry> List(string zip, CancellationToken ct)
        {
            using (var r = new Reader(zip, ct))
                return r.Files.Select(f => new Entry { Name = f.Name, Size = f.Size, IsLink = f.IsLink }).ToList();
        }

        /// <summary>The text of a small entry (settings files), or null when it is missing or longer than maxBytes.</summary>
        public static byte[] Read(string zip, string entry, int maxBytes)
        {
            using (var r = new Reader(zip, CancellationToken.None))
                return r.Read(entry, maxBytes);
        }

        /// <summary>
        /// Extracts everything below root ("" = all) into dest, which must be empty. Left out entries are added to skipped.
        /// bytesDone gets the number of bytes written so far.
        /// </summary>
        public static void Extract(string zip, string root, string dest, List<string> skipped, Action<long> bytesDone, CancellationToken ct)
        {
            using (var r = new Reader(zip, ct))
                r.Extract(root, dest, skipped, bytesDone, ct);
        }

        /// <summary>One entry as a file.</summary>
        public static void ExtractFile(string zip, string entry, string destFile, Action<long> bytesDone, CancellationToken ct)
        {
            using (var r = new Reader(zip, ct))
            {
                var item = r.Find(entry);
                if (item == null || item.IsLink) throw new Exception(I18n.T("project.own.badZip"));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destFile)));
                bool done = false;
                try
                {
                    long total = 0;
                    using (var output = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None))
                        r.CopyEntry(item, output, ref total, bytesDone, ct);
                    done = true;
                }
                finally { if (!done) try { File.Delete(destFile); } catch { } }
            }
        }

        /// <summary>Files that no project wants (macOS / Windows leftovers).</summary>
        internal static bool IsJunk(string name)
        {
            var parts = name.Split('/');
            if (parts.Any(p => p.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))) return true;
            return IsJunkFile(parts[parts.Length - 1]);
        }

        internal static bool IsJunkFile(string file)
        {
            return file.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) || file.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                || file == "Icon\r";
        }

        static readonly Regex Reserved = new Regex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])[ ]*(\.|$)", RegexOptions.IgnoreCase);
        static readonly char[] WindowsBad = { '<', '>', '"', '|', '?', '*' };

        /// <summary>
        /// The entry name as a relative path with '/' (folders keep the trailing '/'), or null when it must not be extracted.
        /// Old Windows tools write '\', so that is normalised before the checks.
        /// </summary>
        internal static string SafeName(string raw, bool windows)
        {
            var name = (raw ?? "").Replace('\\', '/');
            if (name.Length == 0 || name.IndexOf('\0') >= 0 || name.IndexOf(':') >= 0 || name[0] == '/') return null;
            bool folder = name.EndsWith("/");
            var parts = new List<string>();
            foreach (var p in name.Split('/'))
            {
                if (p == "" || p == ".") continue;
                if (p == "..") return null;
                if (windows && p != "Icon\r")
                {
                    if (p.EndsWith(".") || p.EndsWith(" ") || p.IndexOfAny(WindowsBad) >= 0 || p.Any(c => c < 32) || Reserved.IsMatch(p)) return null;
                }
                parts.Add(p);
            }
            if (parts.Count == 0) return folder ? "" : null;
            return string.Join("/", parts) + (folder ? "/" : "");
        }

        /// <summary>One open zip with its checked entries, for callers that read several of them.</summary>
        internal sealed class Reader : IDisposable
        {
            internal class Item
            {
                public string Name;
                public long Size;
                public bool IsLink;
                public ZipArchiveEntry Raw;
            }

            readonly FileStream _stream;
            readonly ZipArchive _zip;
            internal readonly List<Item> Files = new List<Item>();
            internal readonly List<string> Folders = new List<string>();
            readonly Dictionary<string, Item> _byName = new Dictionary<string, Item>(StringComparer.Ordinal);

            public Reader(string zip, CancellationToken ct)
            {
                _stream = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                bool ok = false;
                try
                {
                    _zip = new ZipArchive(_stream, ZipArchiveMode.Read);
                    if (_zip.Entries.Count > MaxEntries) throw new Exception(I18n.T("project.own.badZip"));
                    long sum = 0;
                    int n = 0;
                    foreach (var e in _zip.Entries)
                    {
                        if ((++n & 1023) == 0) ct.ThrowIfCancellationRequested();
                        var name = SafeName(e.FullName, OS.IsWindows);
                        if (name == null) throw new Exception(I18n.T("project.own.unsafeZip", Shown(e.FullName)));
#if !NETFRAMEWORK
                        if (e.IsEncrypted) throw new Exception(I18n.T("project.own.badZip"));
#endif
                        if (name == "" || IsJunk(name.TrimEnd('/'))) continue;
                        if (name.EndsWith("/")) { Folders.Add(name.TrimEnd('/')); continue; }
                        // sizes that cannot be true would overflow the free space check
                        if (e.Length < 0 || e.Length > long.MaxValue / 4 - sum) throw new Exception(I18n.T("project.own.badZip"));
                        sum += e.Length;
                        var item = new Item { Name = name, Size = e.Length, Raw = e, IsLink = ((e.ExternalAttributes >> 16) & 0xF000) == 0xA000 };
                        Files.Add(item);
                        if (!_byName.ContainsKey(name)) _byName[name] = item;
                    }
                    ok = true;
                }
                catch (InvalidDataException) { throw new Exception(I18n.T("project.own.badZip")); }
                finally { if (!ok) Dispose(); }
            }

            static string Shown(string name)
            {
                var s = new string(name.Select(c => c < 32 ? '?' : c).ToArray());
                return s.Length > 120 ? s.Substring(0, 120) + "..." : s;
            }

            public void Dispose()
            {
                if (_zip != null) _zip.Dispose();
                _stream.Dispose();
            }

            public Item Find(string name)
            {
                Item item;
                return name != null && _byName.TryGetValue(name, out item) ? item : null;
            }

            public byte[] Read(string entry, int maxBytes)
            {
                var item = Find(entry);
                if (item == null || item.IsLink || item.Size > maxBytes) return null;
                try
                {
                    long total = 0;
                    using (var m = new MemoryStream())
                    {
                        CopyEntry(item, m, ref total, null, CancellationToken.None);
                        return m.ToArray();
                    }
                }
                catch { return null; }
            }

            /// <summary>Writes one entry; refuses it when it is longer or shorter than declared, or its checksum is wrong.</summary>
            internal void CopyEntry(Item item, Stream output, ref long total, Action<long> bytesDone, CancellationToken ct)
            {
                var buffer = new byte[1 << 17];
                long read = 0;
                uint crc = 0xFFFFFFFF;
                Stream input;
                try { input = item.Raw.Open(); }
                catch (InvalidDataException) { throw new Exception(I18n.T("project.own.badZip")); }
                using (input)
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n;
                        try { n = input.Read(buffer, 0, buffer.Length); }
                        catch (InvalidDataException) { throw new Exception(I18n.T("project.own.badZip")); }
                        if (n <= 0) break;
                        read += n;
                        if (read > item.Size) throw new Exception(I18n.T("project.own.badZip"));
                        for (int i = 0; i < n; i++) crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
                        output.Write(buffer, 0, n);
                        total += n;
                        if (bytesDone != null) bytesDone(total);
                    }
                }
                if (read != item.Size) throw new Exception(I18n.T("project.own.badZip"));
#if !NETFRAMEWORK
                if (~crc != item.Raw.Crc32) throw new Exception(I18n.T("project.own.badZip"));
#endif
            }

            static readonly uint[] CrcTable = MakeCrcTable();

            static uint[] MakeCrcTable()
            {
                var t = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    uint c = i;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                    t[i] = c;
                }
                return t;
            }

            public void Extract(string root, string dest, List<string> skipped, Action<long> bytesDone, CancellationToken ct)
            {
                Directory.CreateDirectory(dest);
                if (Directory.EnumerateFileSystemEntries(dest).Any()) throw new IOException("Not empty: " + dest);
                var prefix = string.IsNullOrEmpty(root) ? "" : root.Trim('/') + "/";
                // what is already there, compared the way this system compares names
                var files = new HashSet<string>(PathRules.Comparer);
                var folders = new HashSet<string>(PathRules.Comparer);
                long total = 0;

                Func<string, bool> makeFolder = rel =>
                {
                    if (rel == "" || folders.Contains(rel)) return true;
                    for (int i = rel.IndexOf('/'); ; i = rel.IndexOf('/', i + 1))
                    {
                        var part = i < 0 ? rel : rel.Substring(0, i);
                        if (files.Contains(part)) return false;
                        folders.Add(part);
                        if (i < 0) break;
                    }
                    var full = Target(dest, rel);
                    try { Directory.CreateDirectory(full); }
                    catch (PathTooLongException) { return false; }
                    catch (IOException) { if (File.Exists(full)) return false; throw; }
                    return true;
                };

                foreach (var folder in Folders)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!folder.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (!makeFolder(folder.Substring(prefix.Length))) skipped.Add(folder.Substring(prefix.Length) + "/");
                }
                foreach (var item in Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!item.Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var rel = item.Name.Substring(prefix.Length);
                    var slash = rel.LastIndexOf('/');
                    if (item.IsLink || files.Contains(rel) || folders.Contains(rel) || !makeFolder(slash < 0 ? "" : rel.Substring(0, slash)))
                    {
                        skipped.Add(rel);
                        continue;
                    }
                    var full = Target(dest, rel);
                    FileStream output;
                    // CreateNew: names this system treats as the same one (case, Unicode form) never overwrite each other
                    try { output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16); }
                    catch (PathTooLongException) { skipped.Add(rel); continue; }
                    catch (IOException) { if (File.Exists(full) || Directory.Exists(full)) { skipped.Add(rel); continue; } throw; }
                    using (output) CopyEntry(item, output, ref total, bytesDone, ct);
                    files.Add(rel);
                    Stamp(item.Raw, full);
                }
            }

            static string Target(string dest, string rel)
            {
                var full = Path.GetFullPath(Path.Combine(dest, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!PathRules.IsUnder(full, dest)) throw new Exception(I18n.T("project.own.unsafeZip", Shown(rel)));
                return full;
            }

            /// <summary>Time of the entry; on macOS / Linux also the executable bit a Unix zip carries.</summary>
            static void Stamp(ZipArchiveEntry entry, string path)
            {
                try { File.SetLastWriteTime(path, entry.LastWriteTime.DateTime); } catch { }
#if !NETFRAMEWORK
                if (OS.IsWindows) return;
                try
                {
                    int mode = (entry.ExternalAttributes >> 16) & 0x1FF;
                    if ((mode & 0x40) != 0) File.SetUnixFileMode(path, (UnixFileMode)(mode & 0x1ED | 0x1A4)); // rwxr-xr-x
                }
                catch { }
#endif
            }
        }
    }
}
