using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Portly.Core
{
    /// <summary>Settings of the "Updates" group: package notices, skipped versions, proxy.</summary>
    public partial class Settings
    {
        // ---------- new package versions ----------
        /// <summary>Day (yyyy-MM-dd) of the last automatic package check; it runs at the first start of a day.</summary>
        public string LastPackageCheck { get { return _ini.Get("updates", "LastPackageCheck", ""); } set { _ini.Set("updates", "LastPackageCheck", value); } }

        /// <summary>Versions the user chose to skip, per package type ("8.6.0|8.6.1").</summary>
        public bool IsSkipped(string type, string version)
        {
            return _ini.Get("skipped", type, "").Split('|').Contains(version, StringComparer.OrdinalIgnoreCase);
        }

        public void Skip(string type, string version)
        {
            var list = _ini.Get("skipped", type, "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (!list.Contains(version, StringComparer.OrdinalIgnoreCase)) list.Add(version);
            // only the latest few matter
            _ini.Set("skipped", type, string.Join("|", list.Skip(Math.Max(0, list.Count - 10))));
        }

        /// <summary>"Later" in Portly 1.x: hidden for this Portly session only (not saved).</summary>
        public static readonly System.Collections.Generic.HashSet<string> LaterThisSession = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Days a notice stays hidden after "Later" / "Hide updates". Only for the session it came back at every start (issue #6).</summary>
        public const int LaterDays = 30;

        /// <summary>"Check for updates": every notice hidden by "Later" shows again.</summary>
        public void ClearLater() { _ini.Set("updates", "Later", ""); }

        /// <summary>Is the notice ("php/8.6.0") hidden by "Later" until a day after today?</summary>
        public bool IsLater(string key)
        {
            return LaterList().Any(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase) && x.Value > DateTime.Today);
        }

        /// <summary>"Later": hide the notice for <see cref="LaterDays"/> days; expired entries are dropped.</summary>
        public void Later(string key)
        {
            var list = LaterList().Where(x => x.Value > DateTime.Today && !string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(new System.Collections.Generic.KeyValuePair<string, DateTime>(key, DateTime.Today.AddDays(LaterDays)));
            _ini.Set("updates", "Later", string.Join("|", list.Select(x => x.Key + "@" + x.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))));
        }

        /// <summary>[updates] Later = "php/8.6.0@2026-12-06|mysql/9.7.4@2026-12-06".</summary>
        System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, DateTime>> LaterList()
        {
            var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, DateTime>>();
            foreach (var part in _ini.Get("updates", "Later", "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int at = part.LastIndexOf('@');
                DateTime until;
                if (at > 0 && DateTime.TryParseExact(part.Substring(at + 1), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out until))
                    list.Add(new System.Collections.Generic.KeyValuePair<string, DateTime>(part.Substring(0, at), until));
            }
            return list;
        }

        // ---------- proxy ----------
        /// <summary>"system" (Windows / Internet Options, default), "none" or "manual".</summary>
        public string ProxyMode
        {
            get { var v = _ini.Get("network", "ProxyMode", "system").ToLowerInvariant(); return v == "none" || v == "manual" ? v : "system"; }
            set { _ini.Set("network", "ProxyMode", value); }
        }
        /// <summary>host:port of the manual proxy.</summary>
        public string ProxyHost { get { return _ini.Get("network", "ProxyHost", "").Trim(); } set { _ini.Set("network", "ProxyHost", (value ?? "").Trim()); } }
        public string ProxyUser { get { return _ini.Get("network", "ProxyUser", ""); } set { _ini.Set("network", "ProxyUser", value ?? ""); } }
        /// <summary>Encrypted with Windows DPAPI (current user), like the MySQL root password.</summary>
        public string ProxyPassword
        {
            get
            {
                var v = _ini.Get("network", "ProxyPassword", "");
                if (v == "") return "";
                try { return Encoding.UTF8.GetString(Secret.Unprotect(Convert.FromBase64String(v), null)); }
                catch { return ""; }
            }
            set
            {
                if (string.IsNullOrEmpty(value)) { _ini.Set("network", "ProxyPassword", ""); return; }
                _ini.Set("network", "ProxyPassword", Convert.ToBase64String(Secret.Protect(Encoding.UTF8.GetBytes(value), null)));
            }
        }
    }
}
