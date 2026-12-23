using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Portly.Core;
using IOFile = System.IO.File;

namespace Portly.Tools
{
    /// <summary>
    /// The database settings a finished project carries in its own files. wp-config.php and .env can be rewritten; every other
    /// format is only pointed at. The password is read to compare it, never kept, logged or shown.
    /// </summary>
    public class ProjectConfig
    {
        /// <summary>"wordpress", "env", "other" or "" (nothing found).</summary>
        public string Kind = "";
        /// <summary>Path below the project folder, with '/'.</summary>
        public string File = "";
        /// <summary>Line of the database name (1-based), 0 = unknown.</summary>
        public int Line;
        /// <summary>"MySQL", "PostgreSQL", "SQLite", "SQL Server", "MongoDB" or "".</summary>
        public string Engine = "";
        public string DbName = "", DbUser = "", DbHost = "";
        /// <summary>wp-config.php / .env in a form where every value can be replaced safely.</summary>
        public bool CanPatch;

        const int MaxConfig = 512 * 1024, MaxOther = 200 * 1024;

        /// <summary>Files are read byte for byte: one char per byte, so writing back changes nothing but the values.</summary>
        static readonly Encoding Bytes = Encoding.GetEncoding(28591);

        /// <summary>Where the files come from: a folder on disk or entries of a zip. Paths are relative, with '/'.</summary>
        internal interface IFiles
        {
            byte[] Read(string path, int maxBytes);
            IEnumerable<string> FileNames(string folder);
            /// <summary>The folders at the top.</summary>
            IEnumerable<string> FolderNames();
        }

        class Folder : IFiles
        {
            public string Dir;

            public byte[] Read(string path, int maxBytes)
            {
                try
                {
                    var f = new FileInfo(Full(Dir, path));
                    return f.Exists && f.Length <= maxBytes ? IOFile.ReadAllBytes(f.FullName) : null;
                }
                catch { return null; }
            }

            public IEnumerable<string> FileNames(string folder)
            {
                try
                {
                    var d = folder == "" ? Dir : Full(Dir, folder);
                    return Directory.Exists(d) ? Directory.GetFiles(d).Select(Path.GetFileName).ToArray() : new string[0];
                }
                catch { return new string[0]; }
            }

            public IEnumerable<string> FolderNames()
            {
                try { return Directory.GetDirectories(Dir).Select(Path.GetFileName).ToArray(); }
                catch { return new string[0]; }
            }
        }

        static readonly string[] WebFolderNames = { "public", "public_html", "web", "httpdocs", "htdocs", "www", "html" };

        /// <summary>The website folders at the top, spelled as they are (it matters on Linux).</summary>
        static List<string> WebFolders(IFiles files)
        {
            return files.FolderNames().Where(f => WebFolderNames.Contains(f, StringComparer.OrdinalIgnoreCase))
                .OrderBy(f => Array.IndexOf(WebFolderNames, f.ToLowerInvariant())).ToList();
        }

        static string Full(string dir, string relative) { return Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar)); }

        /// <param name="dir">Project folder.</param>
        public static ProjectConfig Detect(string dir) { return Detect(new Folder { Dir = dir }); }

        internal static ProjectConfig Detect(IFiles files)
        {
            ProjectConfig wordpress = null;
            var web = WebFolders(files);
            foreach (var sub in new[] { "" }.Concat(web))
            {
                var path = sub == "" ? "wp-config.php" : sub + "/wp-config.php";
                var bytes = files.Read(path, MaxConfig);
                if (bytes == null) continue;
                var wp = WordPress.Parse(Bytes.GetString(bytes));
                if (!wp.Values.Any(v => v.Count > 0)) continue;
                wordpress = new ProjectConfig { Kind = "wordpress", File = path, Engine = "MySQL", CanPatch = wp.CanPatch && !IsUtf16(bytes) };
                var name = wp.Single(0);
                if (name != null) { wordpress.DbName = name.Value; wordpress.Line = name.Line; }
                if (wp.Single(1) != null) wordpress.DbUser = wp.Single(1).Value;
                if (wp.Single(3) != null) wordpress.DbHost = wp.Single(3).Value;
                break;
            }
            if (wordpress != null && wordpress.CanPatch) return wordpress;

            // .env next to the code, or else in the website folder
            var env = new[] { "" }.Concat(web).Select(sub => DetectEnv(files, sub == "" ? "" : sub + "/")).FirstOrDefault(e => e != null);
            if (env != null && (wordpress == null || env.CanPatch)) return env;
            if (wordpress != null) return wordpress;
            return DetectOther(files) ?? new ProjectConfig();
        }

        static bool IsUtf16(byte[] b) { return b.Length >= 2 && (b[0] == 0xFF && b[1] == 0xFE || b[0] == 0xFE && b[1] == 0xFF); }

        /// <summary>The project's own settings already are these (then nothing has to be changed).</summary>
        public bool Matches(string dir, string db, string user, string password, int port)
        {
            var bytes = File == "" ? null : new Folder { Dir = dir }.Read(File, MaxConfig);
            if (bytes == null) return false;
            var text = Bytes.GetString(bytes);
            if (Kind == "wordpress")
            {
                var wp = WordPress.Parse(text);
                string name = wp.Literal(0), u = wp.Literal(1), pass = wp.Literal(2), host = wp.Literal(3);
                if (name == null || u == null || pass == null || host == null) return false;
                var colon = host.LastIndexOf(':');
                var p = 3306;
                if (colon > 0 && int.TryParse(host.Substring(colon + 1), out p)) host = host.Substring(0, colon);
                else p = 3306;
                return name == db && u == user && pass == password && IsLocal(host) && p == port;
            }
            if (Kind == "env")
            {
                if (EnvOverrides(new Folder { Dir = dir }, FolderOf(File))) return false;
                var env = Env.Parse(text);
                if (env.Value("DB_DATABASE") != db || env.Value("DB_USERNAME") != user) return false;
                if ((env.Has("DB_PASSWORD") ? env.Value("DB_PASSWORD") : "") != password) return false;
                if (env.Has("DB_HOST") && !IsLocal(env.Value("DB_HOST"))) return false;
                return (env.Has("DB_PORT") ? env.Value("DB_PORT") : "3306") == port.ToString();
            }
            return false;
        }

        /// <summary>"localhost" means the Unix socket on macOS / Linux, which PHP does not look for where Portly puts it.</summary>
        static bool IsLocal(string host)
        {
            return host == "127.0.0.1" || (OS.IsWindows && string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Writes the values (and APP_URL in a .env when url is not null), after saving the original in backupDir.
        /// Returns null, or the error text; after an error the file is as it was. Should it be impossible to put it back,
        /// backupFile stays set together with the error: the original is there.
        /// </summary>
        public string Patch(string dir, string db, string user, string password, int port, string url, string backupDir, out string backupFile)
        {
            backupFile = null;
            var path = Full(dir, File);
            byte[] original = null;
            bool written = false;
            try
            {
                original = IOFile.ReadAllBytes(path);
                if (IsUtf16(original) || original.Length > MaxConfig) return I18n.T("project.own.patchForm");
                var text = Bytes.GetString(original);
                var host = "127.0.0.1";
                string changed;
                if (Kind == "wordpress")
                {
                    var wp = WordPress.Parse(text);
                    if (!wp.CanPatch) return I18n.T("project.own.patchForm");
                    changed = wp.Replace(new[] { db, user, password, host + (port == 3306 ? "" : ":" + port) });
                }
                else if (Kind == "env")
                {
                    var env = Env.Parse(text);
                    if (!env.CanPatch || EnvOverrides(new Folder { Dir = dir }, FolderOf(File))) return I18n.T("project.own.patchForm");
                    changed = env.Replace(db, user, password, host, port, url);
                }
                else return I18n.T("project.own.patchForm");

                backupFile = SaveBackup(backupDir, Path.GetFileName(path), original);
                var bytes = Bytes.GetBytes(changed);
                written = true;
                SafeWrite(path, bytes);
                if (!Matches(dir, db, user, password, port)) throw new IOException(I18n.T("project.own.patchVerify"));
                return null;
            }
            catch (Exception ex)
            {
                if (written && !HasContent(path, original)) try { SafeWrite(path, original); } catch (Exception again) { return ex.Message + " / " + again.Message; }
                backupFile = null;
                return ex.Message;
            }
        }

        internal static bool HasContent(string path, byte[] bytes)
        {
            try { return IOFile.ReadAllBytes(path).SequenceEqual(bytes); }
            catch { return false; }
        }

        /// <summary>
        /// Replaces the content of a file in one step: written next to it first and then swapped in, so a full disk or a
        /// crash never leaves it empty or half written. Retries while another program holds the file, keeps its read-only
        /// attribute and rights, and reads it back. Throws when it cannot be done.
        /// </summary>
        internal static void SafeWrite(string path, byte[] bytes)
        {
            var target = path;
#if !NETFRAMEWORK
            var info = new FileInfo(path);
            if (info.Exists && info.LinkTarget != null) target = info.ResolveLinkTarget(true).FullName;
#endif
            // the same extension at the end: should it ever be left behind, a .php file is run and not shown
            var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(target)), ".portly-new-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-" + Path.GetFileName(target));
            bool readOnly = false;
            try
            {
                IOFile.WriteAllBytes(temp, new byte[0]);
#if !NETFRAMEWORK
                // it holds a password: only for its owner before the content goes in. The rights of the file it replaces come
                // after that: with a read-only wp-config.php (usual on hosting) it could not be written any more
                if (!OS.IsWindows) IOFile.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#endif
                IOFile.WriteAllBytes(temp, bytes);
#if !NETFRAMEWORK
                if (!OS.IsWindows && IOFile.Exists(target)) IOFile.SetUnixFileMode(temp, IOFile.GetUnixFileMode(target));
#endif
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (!IOFile.Exists(target)) IOFile.Move(temp, target);
                        else
                        {
                            var attributes = IOFile.GetAttributes(target);
                            if ((attributes & FileAttributes.ReadOnly) != 0) { IOFile.SetAttributes(target, attributes & ~FileAttributes.ReadOnly); readOnly = true; }
                            IOFile.Replace(temp, target, null, true);
                        }
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException) || attempt >= 9) throw;
                        System.Threading.Thread.Sleep(300);
                    }
                }
            }
            finally
            {
                try { if (IOFile.Exists(temp)) IOFile.Delete(temp); } catch { }
                if (readOnly) try { IOFile.SetAttributes(target, IOFile.GetAttributes(target) | FileAttributes.ReadOnly); } catch { }
            }
            if (!HasContent(target, bytes)) throw new IOException(I18n.T("project.own.patchVerify"));
        }

        static string SaveBackup(string dir, string name, byte[] bytes)
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, name);
            for (int i = 2; IOFile.Exists(file); i++) file = Path.Combine(dir, name + "." + i);
#if !NETFRAMEWORK
            if (!OS.IsWindows)
            {
                // it holds a password: readable by the current user only
                IOFile.WriteAllBytes(file, new byte[0]);
                IOFile.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
#endif
            IOFile.WriteAllBytes(file, bytes);
            return file;
        }

        /// <summary>A value of the file (one char per byte) as the text PHP sees.</summary>
        static string Decode(string raw) { return Encoding.UTF8.GetString(Bytes.GetBytes(raw)); }

        static string Encode(string value) { return Bytes.GetString(Encoding.UTF8.GetBytes(value ?? "")); }

        static int LineOf(string text, int index)
        {
            int line = 1;
            for (int i = 0; i < index && i < text.Length; i++) if (text[i] == '\n') line++;
            return line;
        }

        // ------------------------------------------------------------------ PHP

        /// <summary>PHP source with comments and inline HTML blanked out, and the places of its string literals.</summary>
        class Php
        {
            /// <summary>Same length as the source; line breaks are kept.</summary>
            public string Code;
            /// <summary>Start (the opening quote) to end (after the closing quote).</summary>
            public Dictionary<int, int> Strings = new Dictionary<int, int>();

            public static Php Scan(string s)
            {
                var php = new Php();
                var code = s.ToCharArray();
                int n = s.Length, i = 0;
                Action<int, int> blank = (from, to) => { for (int k = from; k < to && k < n; k++) if (code[k] != '\r' && code[k] != '\n') code[k] = ' '; };

                // up to the first "<?" everything is HTML; a file without it has no PHP at all
                Func<int, int> open = from =>
                {
                    var at = s.IndexOf("<?", from, StringComparison.Ordinal);
                    if (at < 0) { blank(from, n); return n; }
                    var end = at + 2;
                    if (string.Compare(s, end, "php", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) end += 3;
                    else if (end < n && s[end] == '=') end++;
                    blank(from, end);
                    return end;
                };
                i = open(0);
                while (i < n)
                {
                    char c = s[i], d = i + 1 < n ? s[i + 1] : '\0';
                    if (c == '?' && d == '>') { blank(i, i + 2); i = open(i + 2); }
                    else if (c == '/' && d == '*')
                    {
                        var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        end = end < 0 ? n : end + 2;
                        blank(i, end);
                        i = end;
                    }
                    else if (c == '/' && d == '/' || c == '#' && d != '[')
                    {
                        int end = i;
                        while (end < n && s[end] != '\n' && !(s[end] == '?' && end + 1 < n && s[end + 1] == '>')) end++;
                        blank(i, end);
                        i = end;
                    }
                    else if (c == '\'' || c == '"' || c == '`')
                    {
                        int end = i + 1;
                        while (end < n && s[end] != c) end += s[end] == '\\' ? 2 : 1;
                        if (end >= n) { blank(i + 1, n); break; }
                        php.Strings[i] = end + 1;
                        i = end + 1;
                    }
                    else if (c == '<' && d == '<' && i + 2 < n && s[i + 2] == '<')
                    {
                        // heredoc / nowdoc: skip to the line that starts with the closing word
                        var m = new Regex("\\G<<<[ \\t]*([\"']?)([A-Za-z_][A-Za-z0-9_]*)\\1\\r?\\n").Match(s, i);
                        if (!m.Success) { i += 3; continue; }
                        var close = new Regex("\\n[ \\t]*" + m.Groups[2].Value + "(?![A-Za-z0-9_])").Match(s, i + m.Length - 1);
                        var end = close.Success ? close.Index + close.Length : n;
                        blank(i + m.Length, end);
                        i = end;
                    }
                    else i++;
                }
                php.Code = new string(code);
                return php;
            }
        }

        class PhpValue
        {
            /// <summary>Decoded text, or null when the value is not a plain string.</summary>
            public string Value;
            public int Start, End, Line;
            public char Quote;
        }

        class WordPress
        {
            static readonly string[] Keys = { "DB_NAME", "DB_USER", "DB_PASSWORD", "DB_HOST" };
            public string Text;
            public List<PhpValue>[] Values = new List<PhpValue>[4];

            public bool CanPatch { get { return Values.All(v => v.Count == 1 && v[0].Value != null); } }
            public PhpValue Single(int key) { return Values[key].Count == 1 && Values[key][0].Value != null ? Values[key][0] : null; }
            public string Literal(int key) { var v = Single(key); return v == null ? null : v.Value; }

            public static WordPress Parse(string text)
            {
                var wp = new WordPress { Text = text };
                var php = Php.Scan(text);
                var code = php.Code;
                for (int k = 0; k < 4; k++) wp.Values[k] = new List<PhpValue>();

                // define( 'NAME', value )
                var define = new Regex(@"(?<![A-Za-z0-9_$\x80-\xFF>:])define[ \t\r\n]*\([ \t\r\n]*", RegexOptions.IgnoreCase);
                foreach (Match m in define.Matches(code))
                {
                    int at = m.Index + m.Length, end;
                    if (InString(php, m.Index) || !php.Strings.TryGetValue(at, out end)) continue;
                    var key = Array.IndexOf(Keys, text.Substring(at + 1, end - at - 2));
                    if (key < 0) continue;
                    var value = new PhpValue { Line = LineOf(text, m.Index) };
                    wp.Values[key].Add(value);
                    int i = Skip(code, end);
                    if (i >= code.Length || code[i] != ',') continue;
                    i = Skip(code, i + 1);
                    int close;
                    if (!php.Strings.TryGetValue(i, out close)) continue;
                    var after = Skip(code, close);
                    if (after >= code.Length || code[after] != ')' && code[after] != ',') continue;
                    value.Start = i;
                    value.End = close;
                    value.Quote = text[i];
                    value.Value = Literal(text.Substring(i + 1, close - i - 2), text[i]);
                }
                // const DB_NAME = ...; defines it too, in a form that is not rewritten
                foreach (Match m in Regex.Matches(code, @"(?<![A-Za-z0-9_$])const[ \t\r\n]+(DB_NAME|DB_USER|DB_PASSWORD|DB_HOST)[ \t\r\n]*="))
                    if (!InString(php, m.Index)) wp.Values[Array.IndexOf(Keys, m.Groups[1].Value)].Add(new PhpValue { Line = LineOf(text, m.Index) });
                return wp;
            }

            static bool InString(Php php, int index) { return php.Strings.Any(x => index > x.Key && index < x.Value); }

            static int Skip(string code, int i)
            {
                while (i < code.Length && (code[i] == ' ' || code[i] == '\t' || code[i] == '\r' || code[i] == '\n')) i++;
                return i;
            }

            /// <summary>The value of a quoted string, or null when it holds variables (or anything this does not decode).</summary>
            static string Literal(string raw, char quote)
            {
                if (quote == '`') return null;
                var sb = new StringBuilder();
                for (int i = 0; i < raw.Length; i++)
                {
                    char c = raw[i];
                    if (quote == '"' && c == '$') return null;
                    if (c != '\\' || i + 1 >= raw.Length) { sb.Append(c); continue; }
                    char e = raw[i + 1];
                    if (e == '\\' || e == quote || (quote == '"' && e == '$')) { sb.Append(e); i++; }
                    else if (quote == '"' && "nrtvef01234567xu".IndexOf(e) >= 0) return null;
                    else sb.Append(c);
                }
                return Decode(sb.ToString());
            }

            public string Replace(string[] values)
            {
                var sb = new StringBuilder(Text);
                var list = Enumerable.Range(0, 4).Select(k => new { V = Values[k][0], New = values[k] }).OrderByDescending(x => x.V.Start);
                foreach (var x in list)
                {
                    var v = Encode(x.New).Replace("\\", "\\\\");
                    v = x.V.Quote == '\'' ? v.Replace("'", "\\'") : v.Replace("\"", "\\\"").Replace("$", "\\$");
                    sb.Remove(x.V.Start, x.V.End - x.V.Start).Insert(x.V.Start, x.V.Quote + v + x.V.Quote);
                }
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ .env

        class EnvValue
        {
            /// <summary>Decoded text, or null when it refers to variables or is not closed properly.</summary>
            public string Value;
            /// <summary>The value including its quotes.</summary>
            public int Start, End, Line;
            /// <summary>End of the line the value ends on (before the line break).</summary>
            public int LineEnd;
            public char Quote;
            public string Prefix = "";
        }

        class Env
        {
            public string Text;
            public Dictionary<string, List<EnvValue>> Keys = new Dictionary<string, List<EnvValue>>(StringComparer.Ordinal);

            static readonly Regex Assign = new Regex(@"\G[ \t]*(export[ \t]+)?([A-Za-z_][A-Za-z0-9_.]*)[ \t]*=[ \t]*");

            public bool Has(string key) { return Keys.ContainsKey(key); }
            public EnvValue Last(string key) { List<EnvValue> l; return Keys.TryGetValue(key, out l) ? l[l.Count - 1] : null; }
            public string Value(string key) { var v = Last(key); return v == null ? null : v.Value; }

            public static Env Parse(string text)
            {
                var env = new Env { Text = text };
                int i = text.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal) ? 3 : 0, n = text.Length;
                while (i < n)
                {
                    var m = Assign.Match(text, i);
                    if (!m.Success) { i = NextLine(text, i); continue; }
                    var v = new EnvValue { Start = i + m.Length, Line = LineOf(text, i), Prefix = m.Groups[1].Value };
                    int at = v.Start;
                    if (at < n && (text[at] == '"' || text[at] == '\''))
                    {
                        v.Quote = text[at];
                        // the closing quote may be many lines down (keys, certificates): those lines are not settings
                        int end = at + 1;
                        while (end < n && text[end] != v.Quote) end += v.Quote == '"' && text[end] == '\\' ? 2 : 1;
                        if (end >= n) { v.End = LineEnd(text, at); v.LineEnd = v.End; }
                        else
                        {
                            v.End = end + 1;
                            v.LineEnd = LineEnd(text, v.End);
                            var rest = text.Substring(v.End, v.LineEnd - v.End).Trim(' ', '\t');
                            if (rest == "" || rest[0] == '#') v.Value = Unquote(text.Substring(at + 1, end - at - 1), v.Quote);
                        }
                    }
                    else
                    {
                        v.LineEnd = LineEnd(text, at);
                        var raw = text.Substring(at, v.LineEnd - at);
                        var comment = raw.StartsWith("#", StringComparison.Ordinal) ? 0 : -1;
                        for (int k = 1; comment < 0 && k < raw.Length; k++) if (raw[k] == '#' && (raw[k - 1] == ' ' || raw[k - 1] == '\t')) comment = k;
                        if (comment >= 0) raw = raw.Substring(0, comment);
                        raw = raw.TrimEnd(' ', '\t');
                        v.End = at + raw.Length;
                        if (raw.IndexOf('$') < 0) v.Value = Decode(raw);
                    }
                    List<EnvValue> list;
                    if (!env.Keys.TryGetValue(m.Groups[2].Value, out list)) env.Keys[m.Groups[2].Value] = list = new List<EnvValue>();
                    list.Add(v);
                    i = NextLine(text, v.End);
                }
                return env;
            }

            static int LineEnd(string s, int from)
            {
                var i = from;
                while (i < s.Length && s[i] != '\r' && s[i] != '\n') i++;
                return i;
            }

            static int NextLine(string s, int from)
            {
                var i = s.IndexOf('\n', from);
                return i < 0 ? s.Length : i + 1;
            }

            static string Unquote(string raw, char quote)
            {
                if (quote == '\'') return Decode(raw);
                var sb = new StringBuilder();
                for (int i = 0; i < raw.Length; i++)
                {
                    char c = raw[i];
                    if (c == '$') return null;
                    if (c != '\\' || i + 1 >= raw.Length) { sb.Append(c); continue; }
                    char e = raw[i + 1];
                    if (e == '\\' || e == '"' || e == '$') { sb.Append(e); i++; }
                    else if ("nrtvf".IndexOf(e) >= 0) return null;
                    else sb.Append(c);
                }
                return Decode(sb.ToString());
            }

            /// <summary>
            /// DB_DATABASE and DB_USERNAME are there (the Laravel names: without them other keys may be read), no database key
            /// appears twice and all are plain values.
            /// </summary>
            public bool CanPatch
            {
                get
                {
                    var conn = (Value("DB_CONNECTION") ?? "").ToLowerInvariant();
                    if (Has("DB_CONNECTION") && conn != "mysql" && conn != "mariadb") return false;
                    if (!Has("DB_DATABASE") || !Has("DB_USERNAME")) return false;
                    foreach (var key in new[] { "DB_CONNECTION", "DB_HOST", "DB_PORT", "DB_DATABASE", "DB_USERNAME", "DB_PASSWORD" })
                        if (Has(key) && (Keys[key].Count != 1 || Keys[key][0].Value == null)) return false;
                    return true;
                }
            }

            /// <summary>
            /// Missing DB_HOST and DB_PASSWORD lines are added after DB_DATABASE; DB_PORT only when the port is not 3306.
            /// </summary>
            public string Replace(string db, string user, string password, string host, int port, string url)
            {
                var changes = new List<Tuple<int, int, string>>();   // start, length, text
                var missing = new StringBuilder();
                var anchor = Last("DB_DATABASE");
                var newline = Text.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
                Action<string, string> set = (key, value) =>
                {
                    var v = Last(key);
                    if (v != null)
                    {
                        if (v.Value != value) changes.Add(Tuple.Create(v.Start, v.End - v.Start, Write(value, v.Quote)));
                    }
                    else missing.Append(newline + anchor.Prefix + key + "=" + Write(value, '\0'));
                };
                if (Value("DB_HOST") == null || !IsLocal(Value("DB_HOST"))) set("DB_HOST", host);
                if (Has("DB_PORT") || port != 3306) set("DB_PORT", port.ToString());
                set("DB_DATABASE", db);
                set("DB_USERNAME", user);
                set("DB_PASSWORD", password);
                var app = Last("APP_URL");
                if (url != null && app != null && Keys["APP_URL"].Count == 1 && app.Value != null)
                    changes.Add(Tuple.Create(app.Start, app.End - app.Start, Write(url, app.Quote)));
                if (missing.Length > 0) changes.Add(Tuple.Create(anchor.LineEnd, 0, missing.ToString()));

                var sb = new StringBuilder(Text);
                foreach (var c in changes.OrderByDescending(c => c.Item1).ThenByDescending(c => c.Item2))
                    sb.Remove(c.Item1, c.Item2).Insert(c.Item1, c.Item3);
                return sb.ToString();
            }

            /// <summary>Keeps the quoting of the line where the value allows it.</summary>
            static string Write(string value, char quote)
            {
                value = value ?? "";
                bool bare = Regex.IsMatch(value, @"\A[A-Za-z0-9_.:/@-]*\z");
                bool special = value.IndexOfAny(new[] { '$', '\\', '"' }) >= 0;
                bool apostrophe = value.IndexOf('\'') >= 0;
                var v = Encode(value);
                if (quote == '\'' && !apostrophe) return "'" + v + "'";
                if (quote == '"' && !special) return "\"" + v + "\"";
                if (quote == '\0' && bare) return v;
                if (bare) return v;
                // single quotes are literal for every .env reader
                if (!apostrophe) return "'" + v + "'";
                return "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$") + "\"";
            }
        }

        /// <summary>A .env.local with database settings wins over .env (Symfony and others).</summary>
        static bool EnvOverrides(IFiles files, string folder)
        {
            var bytes = files.Read(folder + ".env.local", MaxConfig);
            if (bytes == null) return false;
            var env = Env.Parse(Bytes.GetString(bytes));
            return env.Keys.Keys.Any(k => k.StartsWith("DB_", StringComparison.Ordinal) || k == "DATABASE_URL");
        }

        /// <summary>"" or "htdocs/".</summary>
        static string FolderOf(string file) { return file.Substring(0, file.LastIndexOf('/') + 1); }

        static ProjectConfig DetectEnv(IFiles files, string folder)
        {
            var file = folder + ".env";
            var bytes = files.Read(file, MaxConfig);
            bool local = EnvOverrides(files, folder);
            if (local) { file = folder + ".env.local"; bytes = files.Read(file, MaxConfig); }
            if (bytes == null) return null;
            var env = Env.Parse(Bytes.GetString(bytes));
            var urlKey = new[] { "DATABASE_URL", "DB_URL" }.FirstOrDefault(k => env.Has(k) && env.Last(k).Value != "");
            bool parts = env.Has("DB_DATABASE") || env.Has("DB_CONNECTION") || env.Has("DB_NAME");
            if (urlKey == null && !parts) return null;

            var c = new ProjectConfig { File = file };
            if (urlKey != null)
            {
                // a connection URL wins over the single keys and is not rewritten; only its engine, name, user and host are read
                var v = env.Last(urlKey);
                var raw = v.Value ?? Bytes.GetString(bytes).Substring(v.Start, v.End - v.Start).Trim('"', '\'');
                c.Kind = "other";
                c.Line = v.Line;
                var m = Regex.Match(raw, @"\A([A-Za-z0-9+_-]+):");
                c.Engine = m.Success ? EngineName(m.Groups[1].Value) : env.Has("DB_CONNECTION") ? EngineName(env.Value("DB_CONNECTION")) : "";
                var url = Regex.Match(raw, @"\A[A-Za-z0-9+_-]+://(?:([^:@/]*)(?::[^@/]*)?@)?([^/:?]*)(?::\d+)?/([^?]*)");
                if (url.Success && c.Engine == "MySQL")
                {
                    c.DbUser = url.Groups[1].Value;
                    c.DbHost = url.Groups[2].Value;
                    c.DbName = url.Groups[3].Value;
                }
                return c;
            }

            c.Kind = local ? "other" : "env";
            c.Engine = env.Has("DB_CONNECTION") ? EngineName(env.Value("DB_CONNECTION")) : "MySQL";
            var name = env.Last("DB_DATABASE") ?? env.Last("DB_NAME") ?? env.Last("DB_CONNECTION");
            c.Line = name.Line;
            if (c.Engine != "MySQL") return c;
            c.DbName = env.Value("DB_DATABASE") ?? env.Value("DB_NAME") ?? "";
            c.DbUser = env.Value("DB_USERNAME") ?? env.Value("DB_USER") ?? "";
            c.DbHost = env.Value("DB_HOST") ?? "";
            c.CanPatch = !local && env.CanPatch && !IsUtf16(bytes);
            return c;
        }

        static string EngineName(string connection)
        {
            var c = (connection ?? "").ToLowerInvariant();
            if (c.StartsWith("pg") || c.Contains("postgres")) return "PostgreSQL";
            if (c.Contains("sqlite")) return "SQLite";
            if (c.Contains("sqlsrv")) return "SQL Server";
            if (c.Contains("mongo")) return "MongoDB";
            return "MySQL";
        }

        // ------------------------------------------------------------------ everything else: find, never edit

        static readonly string[] OtherFolders = { "", "config", "app", "app/config", "app/Config", "application/config", "includes", "include", "inc", "core", "src", "system", "lib", "admin" };

        static readonly string[] NamePatterns =
        {
            @"define\([ \t]*['""](?:DB_NAME|DB_DATABASE|DBNAME)['""][ \t]*,[ \t]*['""](?<v>[^'""\r\n]+)['""]",
            @"\[['""](?:database|db_?name|dbname|database_name)['""]\][ \t]*=[ \t]*['""](?<v>[^'""\r\n]+)['""]",
            @"['""](?:database|db_?name|dbname|database_name|DB_DATABASE)['""][ \t]*=>[ \t]*['""](?<v>[^'""\r\n]+)['""]",
            @"\$(?:db_?name|database|database_?name|vt_?adi|veritabani)[ \t]*=[ \t]*['""](?<v>[^'""\r\n]+)['""]",
            @"(?:mysqli_connect|new[ \t]+mysqli)\([ \t]*['""][^'""\r\n]*['""][ \t]*,[ \t]*['""][^'""\r\n]*['""][ \t]*,[ \t]*['""][^'""\r\n]*['""][ \t]*,[ \t]*['""](?<v>[^'""\r\n]+)['""]",
        };

        static readonly string[] UserPatterns =
        {
            @"define\([ \t]*['""]DB_(?:USER|USERNAME)['""][ \t]*,[ \t]*['""](?<v>[^'""\r\n]*)['""]",
            @"['""](?:username|user|db_?user|database_user)['""][ \t]*(?:=>|\][ \t]*=)[ \t]*['""](?<v>[^'""\r\n]*)['""]",
            @"\$(?:db_?user(?:name)?|username|user)[ \t]*=[ \t]*['""](?<v>[^'""\r\n]*)['""]",
        };

        static readonly string[] HostPatterns =
        {
            @"define\([ \t]*['""]DB_(?:HOST|HOSTNAME|SERVER)['""][ \t]*,[ \t]*['""](?<v>[^'""\r\n]*)['""]",
            @"['""](?:host|hostname|db_?host|database_host)['""][ \t]*(?:=>|\][ \t]*=)[ \t]*['""](?<v>[^'""\r\n]*)['""]",
            @"\$(?:db_?host|host|hostname|servername)[ \t]*=[ \t]*['""](?<v>[^'""\r\n]*)['""]",
        };

        static bool IsSqlite(string file) { return file.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase); }

        static ProjectConfig DetectOther(IFiles files)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool sqlite = false;
            var places = OtherFolders.Concat(WebFolders(files).SelectMany(w => new[] { w, w + "/config", w + "/includes", w + "/inc" }));
            foreach (var folder in places)
            {
                var names = files.FileNames(folder).ToList();
                sqlite |= names.Any(IsSqlite);
                foreach (var f in names.Where(f => f.EndsWith(".php", StringComparison.OrdinalIgnoreCase)
                    && Regex.IsMatch(f, "config|db|database|settings|parameters|ayar|baglan|connect", RegexOptions.IgnoreCase)
                    && !f.EndsWith("-sample.php", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(20))
                {
                    var path = folder == "" ? f : folder + "/" + f;
                    if (!seen.Add(path)) continue;
                    var bytes = files.Read(path, MaxOther);
                    if (bytes == null) continue;
                    var code = Php.Scan(Bytes.GetString(bytes)).Code;

                    var dsn = Regex.Match(code, @"(mysql|pgsql|sqlite)[ \t]*:[^'""\r\n]*?dbname[ \t]*=[ \t]*([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
                    Match name = null;
                    if (!dsn.Success)
                        foreach (var p in NamePatterns)
                        {
                            var m = Regex.Match(code, p, RegexOptions.IgnoreCase);
                            if (m.Success) { name = m; break; }
                        }
                    if (!dsn.Success && name == null)
                    {
                        if (Regex.IsMatch(code, @"['""]sqlite:", RegexOptions.IgnoreCase)) return new ProjectConfig { Kind = "other", File = path, Engine = "SQLite" };
                        continue;
                    }
                    var c = new ProjectConfig { Kind = "other", File = path, Engine = dsn.Success ? EngineName(dsn.Groups[1].Value) : "MySQL" };
                    c.DbName = Decode(dsn.Success ? dsn.Groups[2].Value : name.Groups["v"].Value);
                    c.Line = LineOf(code, dsn.Success ? dsn.Index : name.Index);
                    c.DbUser = First(code, UserPatterns);
                    c.DbHost = First(code, HostPatterns);
                    return c;
                }
            }
            sqlite |= new[] { "database", "storage", "data", "db" }.Any(d => files.FileNames(d).Any(IsSqlite));
            return sqlite ? new ProjectConfig { Kind = "other", Engine = "SQLite" } : null;
        }

        static string First(string code, string[] patterns)
        {
            foreach (var p in patterns)
            {
                var m = Regex.Match(code, p, RegexOptions.IgnoreCase);
                if (m.Success) return Decode(m.Groups["v"].Value);
            }
            return "";
        }
    }
}
