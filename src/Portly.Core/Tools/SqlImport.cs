using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Portly.Core;

namespace Portly.Tools
{
    /// <summary>
    /// Large SQL import: .sql, .sql.gz or .zip (first .sql inside) streamed into the mysql client line by line,
    /// so a file of several GB never sits in memory. Compatibility fixes (DumpFilter) are applied on the way.
    /// </summary>
    public static class SqlImport
    {
        public class Result
        {
            public bool Ok;
            public bool Cancelled;
            public int Errors;
            public string Message = "";
            public long Line;
            public string Statement = "";
            /// <summary>SingleDatabase: the names, when the file holds more than one database (nothing more was imported).</summary>
            public string OtherDatabases;
        }

        public static bool IsSupported(string file)
        {
            var f = (file ?? "").ToLowerInvariant();
            if (f.EndsWith(".tar.gz")) return false;   // an archive of files, not a dump
            return f.EndsWith(".sql") || f.EndsWith(".gz") || f.EndsWith(".zip");
        }

        /// <summary>
        /// Opens the SQL text as bytes. <paramref name="counter"/> counts the bytes that make up <paramref name="total"/>.
        /// A UTF-8 byte order mark is left out; a UTF-16 file (with its mark) is turned into UTF-8. Everything else stays as it is.
        /// </summary>
        static Stream Open(string file, out CountingStream counter, out long total)
        {
            var raw = OpenRaw(file, out counter, out total);
            try
            {
                var head = new byte[3];
                int n = Fill(raw, head, 0, 3);
                if (n >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF)))
                    return new Utf8FromUtf16(new PrefixStream(head, 2, n - 2, raw), head[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode);
                if (n == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return raw;
                return new PrefixStream(head, 0, n, raw);
            }
            catch { raw.Dispose(); throw; }
        }

        static Stream OpenRaw(string file, out CountingStream counter, out long total)
        {
            var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            var lower = file.ToLowerInvariant();
            if (lower.EndsWith(".zip"))
            {
                var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));
                if (entry == null) { zip.Dispose(); throw new Exception(I18n.T("sqlimp.noSqlInZip")); }
                total = entry.Length;
                counter = new CountingStream(entry.Open(), zip);
                return counter;
            }
            total = fs.Length;
            counter = new CountingStream(fs, null);
            if (lower.EndsWith(".gz")) return new GZipStream(counter, CompressionMode.Decompress);
            return counter;
        }

        /// <summary>Extra rules for a dump whose origin is unknown ("My own files").</summary>
        public class ImportOptions
        {
            /// <summary>Log in with this account instead of root (Database.CreateImportUser).</summary>
            public string User, Password;
            /// <summary>
            /// Everything goes into the given database: USE / CREATE DATABASE / DROP DATABASE are dropped and a second database
            /// in the file stops the import (Result.OtherDatabases).
            /// </summary>
            public bool SingleDatabase;
            /// <summary>Leave the session as the server sets it up (no relaxed sql_mode, foreign keys stay checked).</summary>
            internal bool KeepSession;
            /// <summary>Every "ERROR ..." line of the client, as it arrives.</summary>
            internal Action<string> OnError;
        }

        // ---------------- what kind of file is it ----------------
        const int HeadSize = 64 * 1024;

        static readonly Regex MySqlSigns = new Regex(
            @"(?m)^(?:--[ \t]+(?:MySQL|MariaDB) dump|--[ \t]+phpMyAdmin|--[ \t]+HeidiSQL|/\*![0-9]|/\*M!|[ \t]*(?:CREATE TABLE(?: IF NOT EXISTS)?|INSERT(?: IGNORE)? INTO|DROP TABLE(?: IF EXISTS)?) `)|\bENGINE\s*=\s*\w|\bAUTO_INCREMENT\b");

        static readonly KeyValuePair<string, Regex>[] ForeignSigns =
        {
            Sign("PostgreSQL", @"^(?:-- PostgreSQL database|SET statement_timeout|SET standard_conforming_strings|SELECT pg_catalog\.|COPY [^ ]+ .*FROM stdin;|ALTER TABLE ONLY |CREATE EXTENSION )|^ALTER [A-Z ]+ \S+ OWNER TO |\bnextval\('|::regclass"),
            Sign("SQLite", @"^(?:PRAGMA [a-z_]+\s*=|BEGIN TRANSACTION;|DELETE FROM sqlite_sequence|INSERT INTO ""?sqlite_sequence|CREATE TABLE sqlite_sequence)|\bINTEGER PRIMARY KEY AUTOINCREMENT\b|\bPRIMARY KEY\s*(?:ASC\s+|DESC\s+)?AUTOINCREMENT\b"),
            Sign("SQL Server", @"^(?:GO\s*$|SET ANSI_NULLS |SET QUOTED_IDENTIFIER |SET IDENTITY_INSERT |USE \[|CREATE TABLE \[|INSERT (?:INTO )?\[)|\[dbo\]\.|\bIDENTITY\s*\(\s*\d+\s*,\s*\d+\s*\)"),
        };

        static KeyValuePair<string, Regex> Sign(string name, string pattern) { return new KeyValuePair<string, Regex>(name, new Regex(pattern, RegexOptions.Multiline)); }

        // headers no MySQL tool writes: these win even over MySQL-looking statements (SQLite keeps backticks as typed)
        static readonly Regex SqliteHeader = new Regex(@"(?m)^PRAGMA foreign_keys\s*=");
        static readonly Regex PostgresHeader = new Regex(@"(?m)^-- PostgreSQL database");

        /// <summary>
        /// null when the file looks like a MySQL / MariaDB dump (or nothing speaks against it), otherwise what it is
        /// ("PostgreSQL", "SQLite", "SQL Server", "?"). Looks at the first 64 KB; a file that cannot be read gives null,
        /// so that the import reports why.
        /// </summary>
        public static string ForeignKind(string file)
        {
            try
            {
                var head = new byte[HeadSize];
                int n;
                CountingStream c; long t;
                using (var input = Open(file, out c, out t)) n = Fill(input, head, 0, head.Length);
                var text = Latin1.GetString(head, 0, n);
                if (text.StartsWith("SQLite format 3", StringComparison.Ordinal)) return "SQLite";
                if (text.StartsWith("PGDMP", StringComparison.Ordinal)) return "PostgreSQL";
                if (text.StartsWith("TAPE", StringComparison.Ordinal) && text.IndexOf('\0') >= 0) return "SQL Server";   // .bak
                if (text.IndexOf('\0') >= 0) return "?";   // binary: a dump writes zero bytes as \0
                // only what is SQL counts: a blog post inside an INSERT may well quote another database
                var code = new StringBuilder(text.Length);
                var filter = new DumpFilter(false, new Version(8, 4));
                foreach (var line in text.Split('\n'))
                {
                    if (!filter.InText && !line.StartsWith("INSERT ", StringComparison.OrdinalIgnoreCase)) code.Append(line.TrimEnd('\r')).Append('\n');
                    else if (!filter.InText) code.Append(line.Length > 80 ? line.Substring(0, 80) : line).Append('\n');
                    filter.Apply(line);
                }
                var sql = code.ToString();
                if (SqliteHeader.IsMatch(sql)) return "SQLite";
                if (PostgresHeader.IsMatch(sql)) return "PostgreSQL";
                if (MySqlSigns.IsMatch(sql)) return null;
                foreach (var sign in ForeignSigns)
                    if (sign.Value.IsMatch(sql)) return sign.Key;
                return null;
            }
            catch { return null; }
        }

        // ---------------- character set ----------------
        static Encoding Latin1 { get { return Encoding.GetEncoding(28591); } }

        static readonly Regex SetsCharset = new Regex(@"\bSET\s+(?:NAMES\b|CHARACTER\s+SET\b|(?:@@(?:SESSION\.)?)?character_set_client\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Latin1Tables = new Regex(@"(?:CHARSET\s*=\s*|CHARACTER\s+SET\s*=?\s*)latin1\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// The character set the client announces. A dump that says so itself (SET NAMES ...) overrides it anyway. One that
        /// does not and is not valid UTF-8 comes from an old single-byte setup: read as UTF-8 its letters would be lost.
        /// With latin1 tables the bytes go in as latin1 and come out unchanged for the script that wrote them; otherwise
        /// Turkish letters (Windows-1254 / ISO-8859-9) mean latin5, anything else latin1.
        /// </summary>
        internal static string ConnectionCharset(string file, CancellationToken ct)
        {
            CountingStream c; long t;
            using (var input = Open(file, out c, out t))
            {
                var buf = new byte[HeadSize + 4];
                int n = Fill(input, buf, 0, HeadSize);
                var head = Latin1.GetString(buf, 0, n);
                if (SetsCharset.IsMatch(head)) return "utf8mb4";
                bool latin1Tables = Latin1Tables.IsMatch(head);
                var utf8 = new UTF8Encoding(false, true).GetDecoder();
                var chars = new char[buf.Length + 4];
                bool legacy = false;
                while (n > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!legacy)
                    {
                        int first = 0;
                        while (first < n && buf[first] < 0x80) first++;
                        try
                        {
                            bool mixed = first < n;
                            utf8.GetChars(buf, 0, n, chars, 0, false);
                            // real UTF-8 sequences: taken as proof for the whole file, no need to read on
                            if (mixed && ValidSequence(buf, first, n)) return "utf8mb4";
                        }
                        catch (DecoderFallbackException) { legacy = true; }
                    }
                    if (legacy)
                    {
                        if (latin1Tables) return "latin1";
                        for (int i = 0; i < n; i++)
                        {
                            byte b = buf[i];
                            if (b == 0xD0 || b == 0xDD || b == 0xDE || b == 0xF0 || b == 0xFD || b == 0xFE) return "latin5";
                        }
                    }
                    n = Fill(input, buf, 0, HeadSize);
                    if (!latin1Tables && n > 0) latin1Tables = Latin1Tables.IsMatch(Latin1.GetString(buf, 0, Math.Min(n, HeadSize)));
                }
                return legacy ? "latin1" : "utf8mb4";
            }
        }

        /// <summary>A complete multi-byte sequence at i (the bytes before were checked by the decoder).</summary>
        static bool ValidSequence(byte[] b, int i, int n)
        {
            int len = b[i] >= 0xF0 ? 4 : b[i] >= 0xE0 ? 3 : 2;
            return i + len <= n;
        }

        // ---------------- the import ----------------
        static readonly Dictionary<string, string> ClientSwitches = new Dictionary<string, string>();

        /// <summary>
        /// Switches off the client's own commands (\!, system, source, \. , tee ...), which a dump could otherwise use to run
        /// programs or read files: --binary-mode, plus --skip-commands (MySQL) or --sandbox (MariaDB; its sandbox alone still
        /// allows "connect other-host"). Binary mode also keeps the bytes as they are: without it a CR LF inside a string is
        /// stored as LF (serialized PHP lengths then break). DELIMITER keeps working.
        /// </summary>
        internal static string NoClientCommands()
        {
            var bin = Services.MySqlService.BinDir;
            if (bin == null) return "--binary-mode";
            var exe = Path.Combine(bin, Database.ClientExe("mysql"));
            lock (ClientSwitches)
            {
                string value;
                if (ClientSwitches.TryGetValue(exe, out value)) return value;
                var help = ProcessUtil.Run(exe, "--no-defaults --help", bin, null, 30000);
                value = help.Output.Contains("--skip-commands") ? "--skip-commands --binary-mode" : help.Output.Contains("--sandbox") ? "--sandbox --binary-mode" : "--binary-mode";
                if (help.Ok) ClientSwitches[exe] = value;
                return value;
            }
        }

        /// <summary>
        /// Import into <paramref name="database"/> (null: the file chooses with USE / CREATE DATABASE).
        /// force = continue after errors (used for whole dumps); otherwise stop at the first error and report its line.
        /// </summary>
        public static Result Run(string file, string database, bool force, Action<long, long> progress, CancellationToken ct)
        {
            return Run(file, database, force, progress, ct, null);
        }

        /// <summary>
        /// Run with the rules for a dump of unknown origin. With options the session starts without strict mode and foreign key
        /// checks (as a mysqldump file sets them itself): old dumps with zero dates or any table order load.
        /// </summary>
        public static Result Run(string file, string database, bool force, Action<long, long> progress, CancellationToken ct, ImportOptions options)
        {
            var res = new Result();
            if (database != null && !Database.IsValidName(database)) { res.Message = I18n.T("err.dbName"); return res; }
            bool single = options != null && options.SingleDatabase;
            var user = options != null ? options.User : null;
            // without a database of our own the statements of a single-database dump would have nowhere to go
            if (single && database == null) { res.Message = I18n.T("err.dbName"); return res; }
            CountingStream counter;
            long total;
            string cnf = null;
            var errors = new StringBuilder();
            System.Diagnostics.Process p = null;
            try
            {
                var args = "--default-character-set=" + ConnectionCharset(file, ct) + " " + NoClientCommands() +
                    " --local-infile=0 --max-allowed-packet=1G" +
                    (options != null && !options.KeepSession ? " --init-command=\"SET SESSION sql_mode='NO_AUTO_VALUE_ON_ZERO', foreign_key_checks=0\"" : "") +
                    (force ? " --force" : "") + (database != null ? " \"" + database + "\"" : "");
                using (var input = Open(file, out counter, out total))
                {
                    ct.ThrowIfCancellationRequested();
                    var filter = DumpFilter.ForActive(single);
                    p = user == null ? Database.StartClient("mysql", args, out cnf)
                                     : Database.StartClient("mysql", args, out cnf, user, options.Password ?? "");
                    var proc = p;
                    p.ErrorDataReceived += (o, e) =>
                    {
                        if (string.IsNullOrEmpty(e.Data)) return;
                        lock (errors) { if (e.Data.StartsWith("ERROR")) res.Errors++; if (errors.Length < 20000) errors.AppendLine(e.Data); }
                        if (options != null && options.OnError != null && e.Data.StartsWith("ERROR")) options.OnError(e.Data);
                    };
                    p.OutputDataReceived += (o, e) => { };
                    p.BeginErrorReadLine();
                    p.BeginOutputReadLine();
                    using (ct.Register(() => ProcessUtil.KillTree(proc.Id)))
                    {
                        long lastReport = -1;
                        try
                        {
                            var reader = new LineReader(input);
                            // MySQL's client on Windows reads its input in text mode, binary mode or not: CR LF arrives as LF
                            var writer = new LineWriter(p.StandardInput.BaseStream, OS.IsWindows && !Services.MySqlService.IsMariaDb);
                            string line;
                            while ((line = reader.Next()) != null)
                            {
                                if (ct.IsCancellationRequested || p.HasExited) break;
                                var sql = filter.Apply(line);
                                if (filter.Abort) break;
                                writer.Write(sql);
                                if (progress != null && counter.Count - lastReport >= 256 * 1024)
                                {
                                    lastReport = counter.Count;
                                    progress(Math.Min(counter.Count, total), total);
                                }
                            }
                            // closing the input makes the client run what it still holds: not wanted after an abort
                            if (filter.Abort) ProcessUtil.KillTree(p.Id);
                            else
                            {
                                writer.Flush();
                            }
                        }
                        catch (IOException) { }   // the client stopped at an error: the pipe is closed
                        catch { ProcessUtil.KillTree(p.Id); throw; }   // damaged file: nothing half-read may still run
                        // end of input: the client runs the rest and ends
                        try { p.StandardInput.BaseStream.Close(); } catch (IOException) { }
                        p.WaitForExit();
                        if (progress != null && !ct.IsCancellationRequested && !filter.Abort) progress(total, total);
                    }
                    if (ct.IsCancellationRequested || filter.Abort)
                    {
                        // the server may still be busy with the last statement
                        if (user != null) Database.KillConnections(user);
                        if (filter.Abort)
                        {
                            res.OtherDatabases = string.Join(", ", filter.Databases);
                            res.Message = I18n.T("project.own.multiDb", res.OtherDatabases);
                        }
                        else { res.Cancelled = true; res.Message = I18n.T("sqlimp.cancelled"); }
                        return res;
                    }
                    var errText = Database.Clean(new RunResult { Output = errors.ToString() });
                    // force: failed statements are only counted. A client that could not log in or broke off is still a failure.
                    res.Ok = p.ExitCode == 0 || (force && Regex.IsMatch(errText, @"(?m)^ERROR.*at line \d+"));
                    if (!res.Ok || res.Errors > 0)
                    {
                        var first = errText.Split('\n').FirstOrDefault(l => l.StartsWith("ERROR")) ?? errText;
                        res.Message = first;
                        var m = Regex.Match(first, @"at line (\d+)");
                        if (m.Success) { res.Line = long.Parse(m.Groups[1].Value); res.Statement = LineOf(file, res.Line); }
                    }
                }
            }
            catch (OperationCanceledException) { res.Ok = false; res.Cancelled = true; res.Message = I18n.T("sqlimp.cancelled"); }
            catch (Exception ex) { res.Ok = false; res.Message = ex.Message; }
            finally
            {
                if (cnf != null) try { File.Delete(cnf); } catch { }
                if (p != null) p.Dispose();
            }
            if (res.Ok) Log.Info(I18n.T("sqlimp.logDone", Path.GetFileName(file), database ?? "-", res.Errors));
            return res;
        }

        /// <summary>The text of one line of the file (shortened), to show where an error happened.</summary>
        static string LineOf(string file, long number)
        {
            try
            {
                CountingStream c; long t;
                using (var input = Open(file, out c, out t))
                {
                    var reader = new LineReader(input);
                    string line; long n = 0;
                    while ((line = reader.Next()) != null)
                    {
                        if (++n != number) continue;
                        var bytes = Latin1.GetBytes(line.TrimEnd('\r'));
                        string text;
                        try { text = new UTF8Encoding(false, true).GetString(bytes); }
                        catch (DecoderFallbackException)
                        {
                            text = Latin1.GetString(bytes);
                            // latin5 differs from latin1 in six letters (no code page provider on .NET 10)
                            if (ConnectionCharset(file, CancellationToken.None) == "latin5")
                                text = text.Replace('\u00D0', '\u011E').Replace('\u00DD', '\u0130').Replace('\u00DE', '\u015E').Replace('\u00F0', '\u011F').Replace('\u00FD', '\u0131').Replace('\u00FE', '\u015F');
                        }
                        return text.Length > 400 ? text.Substring(0, 400) + " ..." : text;
                    }
                }
            }
            catch { }
            return "";
        }

        static int Fill(Stream s, byte[] buffer, int offset, int count)
        {
            int got = 0, n;
            while (got < count && (n = s.Read(buffer, offset + got, count - got)) > 0) got += n;
            return got;
        }

        /// <summary>
        /// Lines of the file, one char per byte (Latin-1), so that no byte is lost or changed. Only "\n" ends a line (a "\r"
        /// stays), except in files that have none at all (old Mac line ends).
        /// </summary>
        class LineReader
        {
            readonly Stream _in;
            byte[] _buf = new byte[1 << 16];
            int _from, _to;
            bool _eof;
            byte _end = (byte)'\n';

            public LineReader(Stream input)
            {
                _in = input;
                _to = Fill(input, _buf, 0, _buf.Length);
                if (Array.IndexOf(_buf, (byte)'\n', 0, _to) < 0 && Array.IndexOf(_buf, (byte)'\r', 0, _to) >= 0) _end = (byte)'\r';
            }

            public string Next()
            {
                int searched = _from;
                while (true)
                {
                    int at = Array.IndexOf(_buf, _end, searched, _to - searched);
                    if (at >= 0)
                    {
                        var line = Latin1.GetString(_buf, _from, at - _from);
                        _from = at + 1;
                        return line;
                    }
                    if (_eof)
                    {
                        if (_from == _to) return null;
                        var last = Latin1.GetString(_buf, _from, _to - _from);
                        _from = _to;
                        return last;
                    }
                    // keep the started line, at the front; a longer line than the buffer makes it grow
                    int length = _to - _from;
                    if (length * 2 > _buf.Length)
                    {
                        var bigger = new byte[_buf.Length * 2];
                        Buffer.BlockCopy(_buf, _from, bigger, 0, length);
                        _buf = bigger;
                    }
                    else Buffer.BlockCopy(_buf, _from, _buf, 0, length);
                    _from = 0;
                    searched = length;
                    int n = _in.Read(_buf, length, _buf.Length - length);
                    _to = length + n;
                    _eof = n == 0;
                }
            }
        }

        /// <summary>The counterpart of LineReader: chars back to the same bytes, "\n" behind every line.</summary>
        class LineWriter
        {
            readonly Stream _out;
            readonly byte[] _buf = new byte[1 << 16];
            int _used;

            readonly bool _doubleCr;

            /// <summary>doubleCr: the reader turns CR LF into LF, so a line ending in CR gets a second one.</summary>
            public LineWriter(Stream output, bool doubleCr) { _out = output; _doubleCr = doubleCr; }

            public void Write(string line)
            {
                // piece by piece: the pipe takes long lines (extended inserts) faster in small writes
                for (int at = 0; at < line.Length; )
                {
                    if (_used == _buf.Length) Flush();
                    int n = Math.Min(line.Length - at, _buf.Length - _used);
                    Latin1.GetBytes(line, at, n, _buf, _used);
                    at += n;
                    _used += n;
                }
                if (_doubleCr && line.Length > 0 && line[line.Length - 1] == '\r')
                {
                    if (_used == _buf.Length) Flush();
                    _buf[_used++] = (byte)'\r';
                }
                if (_used == _buf.Length) Flush();
                _buf[_used++] = (byte)'\n';
            }

            public void Flush()
            {
                if (_used == 0) return;
                _out.Write(_buf, 0, _used);
                _out.Flush();
                _used = 0;
            }
        }

        /// <summary>Gives the bytes that were already read for the BOM check first.</summary>
        class PrefixStream : ReadOnlyStream
        {
            readonly byte[] _head;
            readonly Stream _rest;
            int _at, _left;

            public PrefixStream(byte[] head, int offset, int count, Stream rest) { _head = head; _at = offset; _left = count; _rest = rest; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_left == 0) return _rest.Read(buffer, offset, count);
                int n = Math.Min(count, _left);
                Buffer.BlockCopy(_head, _at, buffer, offset, n);
                _at += n;
                _left -= n;
                return n;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _rest.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>UTF-16 in (the mark already taken off), UTF-8 out: the client cannot read UTF-16.</summary>
        class Utf8FromUtf16 : ReadOnlyStream
        {
            readonly Stream _in;
            readonly Decoder _decoder;
            readonly Encoder _encoder = new UTF8Encoding(false).GetEncoder();
            readonly byte[] _raw = new byte[32 * 1024];
            readonly char[] _chars = new char[32 * 1024];
            readonly byte[] _ready = new byte[128 * 1024];
            int _at, _length;

            public Utf8FromUtf16(Stream input, Encoding from) { _in = input; _decoder = from.GetDecoder(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                while (_at == _length)
                {
                    int n = _in.Read(_raw, 0, _raw.Length);
                    if (n == 0) return 0;
                    int chars = _decoder.GetChars(_raw, 0, n, _chars, 0);
                    _length = _encoder.GetBytes(_chars, 0, chars, _ready, 0, false);
                    _at = 0;
                }
                int take = Math.Min(count, _length - _at);
                Buffer.BlockCopy(_ready, _at, buffer, offset, take);
                _at += take;
                return take;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _in.Dispose();
                base.Dispose(disposing);
            }
        }

        abstract class ReadOnlyStream : Stream
        {
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        /// <summary>Counts the bytes read through it (progress of the compressed / raw input).</summary>
        class CountingStream : ReadOnlyStream
        {
            readonly Stream _inner;
            readonly IDisposable _owner;
            public long Count;
            public CountingStream(Stream inner, IDisposable owner) { _inner = inner; _owner = owner; }
            public override int Read(byte[] buffer, int offset, int count) { int n = _inner.Read(buffer, offset, count); Count += n; return n; }
            protected override void Dispose(bool disposing)
            {
                if (disposing) { _inner.Dispose(); if (_owner != null) _owner.Dispose(); }
                base.Dispose(disposing);
            }
        }
    }
}
