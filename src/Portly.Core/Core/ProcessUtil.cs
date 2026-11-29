using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Portly.Core
{
    public class RunResult
    {
        public int ExitCode = -1;
        public string Output = "";
        public bool TimedOut;
        public bool Ok { get { return ExitCode == 0 && !TimedOut; } }
    }

    public class PortOwnerInfo
    {
        public int Pid;
        public string Name = "?";
        public string Path = "";
        /// <summary>PID 4 = Windows itself (http.sys: IIS, Web Deploy, ...): cannot be closed.</summary>
        public bool IsSystem { get { return Pid <= 4; } }
        /// <summary>A leftover service of this Portly (a program from bin\, never Portly itself or anything else).</summary>
        public bool IsOurs
        {
            get
            {
                return Path != "" && Pid != Process.GetCurrentProcess().Id
                    && Path.StartsWith(Paths.Bin + "\\", StringComparison.OrdinalIgnoreCase);
            }
        }
        public override string ToString() { return Name + " (PID " + Pid + ")"; }
    }

    public static class ProcessUtil
    {
        /// <summary>Run a command hidden and wait for it. Output = stdout + stderr.</summary>
        public static RunResult Run(string exe, string args, string workDir = null, IDictionary<string, string> env = null, int timeoutMs = 60000, string stdin = null)
        {
            var res = new RunResult();
            var psi = new ProcessStartInfo(exe, args ?? "")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin != null,
                WorkingDirectory = workDir ?? Path.GetDirectoryName(exe),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (env != null) foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            var sb = new StringBuilder();
            try
            {
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (stdin != null)
                    {
                        // .NET Framework would use the console code page: "ş" must reach mysql.exe as UTF-8
                        var bytes = new UTF8Encoding(false).GetBytes(stdin);
                        p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        p.StandardInput.Close();
                    }
                    if (!p.WaitForExit(timeoutMs))
                    {
                        res.TimedOut = true;
                        KillTree(p.Id);
                    }
                    else
                    {
                        p.WaitForExit();
                        res.ExitCode = p.ExitCode;
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine(ex.Message); }
            lock (sb) res.Output = sb.ToString().Trim();
            return res;
        }

        public static void KillTree(int pid)
        {
#if !NETFRAMEWORK
            if (!OS.IsWindows)
            {
                try { using (var p = Process.GetProcessById(pid)) p.Kill(true); } catch { }
                return;
            }
#endif
            // the process first (an nginx master or a php-cgi parent would start new children), then everything it started.
            // In this process, not with taskkill.exe: a new program fails while Windows shuts down (issue #5).
            var tree = new List<int> { pid };
            var started = new Dictionary<int, DateTime>();
            Func<int, DateTime?> startOf = id =>
            {
                DateTime t;
                if (started.TryGetValue(id, out t)) return t;
                try { using (var p = Process.GetProcessById(id)) started[id] = t = p.StartTime; return t; }
                catch { return null; }
            };
            var all = Processes();
            for (int i = 0; i < tree.Count; i++)
            {
                var parentStart = startOf(tree[i]);
                if (parentStart == null) continue;
                foreach (var e in all)
                {
                    if (e.ParentPid != tree[i] || e.Pid == tree[i] || tree.Contains(e.Pid)) continue;
                    // a parent id can belong to a process that ended long ago: a real child started after its parent
                    var childStart = startOf(e.Pid);
                    if (childStart != null && childStart.Value >= parentStart.Value) tree.Add(e.Pid);
                }
            }
            foreach (var id in tree)
                try { using (var p = Process.GetProcessById(id)) p.Kill(); } catch { }
        }

        public struct ProcessEntryInfo { public int Pid, ParentPid; public string Exe; }

        /// <summary>Windows: every running process with its parent id and exe name (a Toolhelp snapshot).</summary>
        public static List<ProcessEntryInfo> Processes()
        {
            var list = new List<ProcessEntryInfo>();
            if (!OS.IsWindows) return list;
            var snap = CreateToolhelp32Snapshot(2 /* processes */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
            try
            {
                var e = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                for (bool more = Process32First(snap, ref e); more; more = Process32Next(snap, ref e))
                    list.Add(new ProcessEntryInfo { Pid = (int)e.Pid, ParentPid = (int)e.ParentPid, Exe = e.Exe });
            }
            finally { CloseHandle(snap); }
            return list;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ProcessEntry
        {
            public uint Size, Usage, Pid;
            public IntPtr Heap;
            public uint Module, Threads, ParentPid;
            public int Priority;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr snapshot, ref ProcessEntry e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry e);

        // ---------------- stopping a server without starting another program ----------------
        // While Windows shuts down, a program started then fails with 0xc0000142 and shows an "Application Error" box
        // (issue #5: "nginx -s quit", mysqladmin): these talk to the running server directly, the way those tools do.

        /// <summary>
        /// Windows: set the named event a server waits on, e.g. nginx "Global\ngx_quit_&lt;pid&gt;" or MySQL "mysqld&lt;pid&gt;_shutdown".
        /// False when the process has no such event.
        /// </summary>
        public static bool SetNamedEvent(string name)
        {
            if (!OS.IsWindows) return false;
            var h = OpenEvent(2 /* EVENT_MODIFY_STATE */, false, name);
            if (h == IntPtr.Zero) return false;
            try { return SetEvent(h); }
            finally { CloseHandle(h); }
        }

        /// <summary>Windows: send a signal to a PostgreSQL server the way pg_ctl does (one byte into \\.\pipe\pgsignal_&lt;pid&gt;). SIGINT (2) = fast shutdown.</summary>
        public static bool SendPgSignal(int pid, byte signal)
        {
            if (!OS.IsWindows) return false;
            var reply = new byte[1];
            int read;
            try { return CallNamedPipe(@"\\.\pipe\pgsignal_" + pid, new[] { signal }, 1, reply, 1, out read, 3000); }
            catch { return false; }
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenEventW")] static extern IntPtr OpenEvent(uint access, bool inherit, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetEvent(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CallNamedPipeW")]
        static extern bool CallNamedPipe(string name, byte[] inBuffer, int inSize, byte[] outBuffer, int outSize, out int read, int timeout);

        // ---------------- graceful stop with Ctrl+C ----------------
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint ev, uint group);
        static readonly object CtrlLock = new object();
#if !NETFRAMEWORK
        [DllImport("libc", EntryPoint = "kill", SetLastError = true)] static extern int sys_kill(int pid, int sig);

        /// <summary>Send a signal (SIGTERM 15, SIGINT 2, SIGHUP 1 ...) on macOS / Linux.</summary>
        public static bool Signal(int pid, int sig) { try { return sys_kill(pid, sig) == 0; } catch { return false; } }
#endif

        /// <summary>Send Ctrl+C to a console process (Apache, MySQL, Redis shut down cleanly on it).</summary>
        public static bool SendCtrlC(Process p, int waitMs)
        {
#if !NETFRAMEWORK
            if (!OS.IsWindows)
            {
                try
                {
                    if (p.HasExited) return true;
                    if (sys_kill(p.Id, 2 /* SIGINT */) != 0) return false;
                    return p.WaitForExit(waitMs);
                }
                catch { return false; }
            }
#endif
            lock (CtrlLock)
            {
                try
                {
                    if (p.HasExited) return true;
                    FreeConsole();
                    if (!AttachConsole((uint)p.Id)) return false;
                    SetConsoleCtrlHandler(IntPtr.Zero, true);
                    GenerateConsoleCtrlEvent(0, 0);
                    bool exited = p.WaitForExit(waitMs);
                    FreeConsole();
                    Thread.Sleep(50);
                    SetConsoleCtrlHandler(IntPtr.Zero, false);
                    return exited;
                }
                catch { try { FreeConsole(); SetConsoleCtrlHandler(IntPtr.Zero, false); } catch { } return false; }
            }
        }

        // ---------------- ports ----------------
        static List<Tuple<int, int>> _excluded;
        static DateTime _excludedAt;

        /// <summary>
        /// Port ranges Windows reserves for Hyper-V / WSL / Docker / WinNAT ("netsh int ipv4 show excludedportrange").
        /// Nothing listens there, but binding fails with "access forbidden" (OS 10013). Cached for a minute.
        /// </summary>
        public static List<Tuple<int, int>> ExcludedRanges()
        {
            if (_excluded != null && _excludedAt > DateTime.Now.AddMinutes(-1)) return _excluded;
            var list = new List<Tuple<int, int>>();
            if (OS.IsWindows) try
            {
                var r = Run("netsh.exe", "int ipv4 show excludedportrange protocol=tcp", null, null, 10000);
                foreach (var line in r.Output.Split('\n'))
                {
                    var parts = line.Trim().Split(new[] { ' ', '\t', '*' }, StringSplitOptions.RemoveEmptyEntries);
                    int a, b;
                    if (parts.Length >= 2 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b) && b >= a) list.Add(Tuple.Create(a, b));
                }
            }
            catch { }
            _excluded = list;
            _excludedAt = DateTime.Now;
            return list;
        }

        public static bool IsPortExcluded(int port) { return ExcludedRanges().Any(r => port >= r.Item1 && port <= r.Item2); }

        public static bool IsPortInUse(int port)
        {
            try
            {
                return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep => ep.Port == port);
            }
            catch (PlatformNotSupportedException) { return CanConnect(port); }
            catch (Exception ex)
            {
                // the listener table could not be read (seen on some Windows PCs): a local connect still tells the truth
                if (!_tableErrorLogged) { _tableErrorLogged = true; Log.Warn("Port check: the listener table could not be read (" + ex.Message + "); a local connection is tried instead."); }
                return CanConnect(port);
            }
        }
        static bool _tableErrorLogged;

        /// <summary>
        /// Something accepts connections on 127.0.0.1 / ::1 at this port. macOS has no listener table in .NET, and on
        /// Windows it is the second opinion when the table does not show a port that is in fact open.
        /// </summary>
        public static bool CanConnect(int port)
        {
            foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            {
                try
                {
                    using (var c = new TcpClient(ip.AddressFamily))
                        if (c.ConnectAsync(ip, port).Wait(300) && c.Connected) return true;
                }
                catch { }
            }
            return false;
        }

/// <summary>Which process listens on the port? Returns "name (PID n)" or "".</summary>
        public static string PortOwner(int port)
        {
            var o = PortOwnerInfo(port);
            return o == null ? "" : o.ToString();
        }

        /// <summary>Process listening on a TCP port (IPv4 or IPv6), or null.</summary>
        public static PortOwnerInfo PortOwnerInfo(int port)
        {
            if (!OS.IsWindows) return UnixPortOwner(port);
            try
            {
                var r = Run("netstat.exe", "-ano -p TCP", null, null, 15000);
                var r6 = Run("netstat.exe", "-ano -p TCPv6", null, null, 15000);
                foreach (var raw in (r.Output + "\n" + r6.Output).Split('\n'))
                {
                    var parts = raw.Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 5 || !parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!parts[1].EndsWith(":" + port)) continue;
                    int pid;
                    if (!int.TryParse(parts[4], out pid)) continue;
                    var info = new PortOwnerInfo { Pid = pid, Name = pid == 4 ? "System" : "?" };
                    try { using (var p = Process.GetProcessById(pid)) info.Name = p.ProcessName + ".exe"; } catch { }
                    info.Path = ProcessPath(pid);
                    return info;
                }
            }
            catch { }
            return null;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        /// <summary>Full exe path of a process (works for most processes without admin rights).</summary>
        /// <summary>lsof ships with macOS and nearly every Linux desktop: "-F pc" prints p&lt;pid&gt; and c&lt;command&gt; lines.</summary>
        static PortOwnerInfo UnixPortOwner(int port)
        {
            try
            {
                var r = Run("lsof", "-nP -iTCP:" + port + " -sTCP:LISTEN -F pc", null, null, 10000);
                int pid = 0;
                string name = "?";
                foreach (var raw in r.Output.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("p") && pid == 0) int.TryParse(line.Substring(1), out pid);
                    else if (line.StartsWith("c") && pid != 0) { name = line.Substring(1); break; }
                }
                if (pid == 0) return null;
                return new PortOwnerInfo { Pid = pid, Name = name, Path = ProcessPath(pid) };
            }
            catch { return null; }
        }

        public static string ProcessPath(int pid)
        {
            if (!OS.IsWindows)
            {
                try { using (var p = Process.GetProcessById(pid)) return p.MainModule != null ? p.MainModule.FileName : ""; }
                catch { return ""; }
            }
            if (pid <= 4) return "";
            IntPtr h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
            }
            finally { CloseHandle(h); }
        }

        /// <summary>First free TCP port from the candidates, skipping the excluded ones.</summary>
        public static int FreePort(IEnumerable<int> candidates, ICollection<int> exclude)
        {
            foreach (var p in candidates)
                if (p > 0 && p < 65536 && !exclude.Contains(p) && !IsPortInUse(p) && !IsPortExcluded(p)) return p;
            for (int p = 20000; p < 21000; p++)
                if (!exclude.Contains(p) && !IsPortInUse(p) && !IsPortExcluded(p)) return p;
            return 0;
        }

        public static string Quote(string s) { return "\"" + s + "\""; }
    }
}
