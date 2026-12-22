using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Portly.Core;
using Portly.Desktop.UI;
using Portly.Services;
using Portly.Tools;

// the UI flow tests replace the engine and the file pickers of the "My own files" panel
[assembly: InternalsVisibleTo("Portly.UiTests")]

namespace Portly.Desktop.Forms
{
    /// <summary>What the "My own files" panel asks the outside world; the tests put fakes here.</summary>
    internal class OwnFilesHooks
    {
        public Func<string, CancellationToken, ProjectImport.Source> Inspect = ProjectImport.Inspect;
        public Func<ProjectImport.Options, string> Validate = ProjectImport.Validate;
        public Func<ProjectImport.Options, ProjectImport.ProgressHandler, CancellationToken, Task<ProjectImport.Result>> Run = ProjectImport.RunAsync;
        public Func<string, ICollection<string>, string> FreeDbName = ProjectImport.FreeDbName;

        public Func<bool> DbRunning = () => ServiceManager.MySql.State == ServiceState.Running;
        public Func<bool> DbInstalled = () => ServiceManager.MySql.IsInstalled;
        public Func<Task> StartDb = () => ServiceManager.StartAsync(ServiceManager.MySql);
        public Func<List<string>> ListDatabases = Database.ListDatabases;

        /// <summary>File pickers: the chosen path, or null.</summary>
        public Func<Window, Task<string>> PickFolder = async w =>
        {
            var picked = await w.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { AllowMultiple = false });
            return picked.Count == 0 ? null : picked[0].TryGetLocalPath();
        };
        public Func<Window, Task<string>> PickZip = w => PickFile(w, I18n.T("project.own.zipFilter"), "*.zip");
        public Func<Window, Task<string>> PickSql = w => PickFile(w, I18n.T("sqlimp.filter"), "*.sql", "*.gz", "*.zip");

        static async Task<string> PickFile(Window w, string name, params string[] patterns)
        {
            var picked = await w.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType(name + " (" + string.Join(";", patterns) + ")") { Patterns = patterns }, FilePickerFileTypes.All },
            });
            return picked.Count == 0 ? null : picked[0].TryGetLocalPath();
        }
    }

    /// <summary>
    /// Removes what a crashed import left behind, never while an import runs (it would take the running one's account away).
    /// </summary>
    static class ImportCleanup
    {
        static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>Held by an import while it runs.</summary>
        public static async Task<IDisposable> Lock()
        {
            await Gate.WaitAsync();
            return new Releaser();
        }

        sealed class Releaser : IDisposable { public void Dispose() { Gate.Release(); } }

        static async Task Run()
        {
            using (await Lock())
            {
                try { await Task.Run(() => ProjectImport.CleanStale()); }
                catch (Exception ex) { Log.Warn("Import cleanup: " + ex.Message); }
            }
        }

        /// <summary>
        /// Once now (staging folders), and, when the database server is not up yet, once more when it first runs: the
        /// temporary import accounts can only be removed then.
        /// </summary>
        public static void Schedule()
        {
            var running = ServiceManager.MySql.State == ServiceState.Running;
            var _ = Run();
            if (running) return;
            Action<Service> later = null;
            int done = 0;
            later = svc =>
            {
                if (svc != ServiceManager.MySql || svc.State != ServiceState.Running || Interlocked.Exchange(ref done, 1) != 0) return;
                ServiceManager.Changed -= later;
                var __ = Run();
            };
            ServiceManager.Changed += later;
        }
    }

    public partial class NewProjectForm
    {
        const string Own = "own";

        internal OwnFilesHooks Hooks = new OwnFilesHooks();

        class SqlItem
        {
            public string Value; // null = no database file
            public string Label;
            public override string ToString() { return Label; }
        }

        // panel
        StackPanel _own, _ownData, _ownDbName;
        TextBlock _ownPath, _ownWebRoot, _ownInPlace, _ownProblem, _ownEngine, _ownDbHint;
        ComboBox _ownSql;
        TextBox _ownDb;
        Button _ownDbUse;
        CheckBox _ownPatch, _ownWpUrl;
        // the rest of the form, rearranged while the panel is shown
        StackPanel _jsSection, _checks;
        Button _jsLink;
        // progress, next to the buttons so it is always in view
        StackPanel _progress;
        ProgressBar _bar;
        TextBlock _step;

        // state
        ProjectImport.Source _source;
        string _sourcePath;
        CancellationTokenSource _inspectCts;
        int _inspectSeq;
        List<string> _databases = new List<string>();
        string _nameSuggested = "", _dbSuggested = "";
        string _typedName;           // the user's own name while an in-place folder locks the box
        bool? _ownDbWanted;          // the user's own tick while no SQL file is chosen
        bool _dbSetting, _inOwn;
        bool _savedDb, _savedSub;    // as the window was before the tile was picked
        bool _running, _closeWhenDone;

        void BuildOwnPanel()
        {
            var folder = Ui.Button(I18n.T("project.own.pickFolder"), async () => await Choose(Hooks.PickFolder), null, "folder");
            var zip = Ui.Button(I18n.T("project.own.pickZip"), async () => await Choose(Hooks.PickZip));
            var pickers = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            pickers.Children.Add(folder);
            pickers.Children.Add(zip);

            _ownPath = Ui.Label("", "small");
            _ownWebRoot = Ui.Label("", "muted small");
            _ownInPlace = Ui.Label(I18n.T("project.own.inPlace"), "muted small");
            _ownProblem = Ui.Label("", "error");
            _ownEngine = Ui.Label("", "small", Ui.Orange);

            _ownSql = new ComboBox { Width = 360 };
            AutomationProperties.SetName(_ownSql, I18n.T("project.own.sql"));
            _ownSql.SelectionChanged += (s, e) => UpdateOwn();
            var sqlPick = Ui.Button(I18n.T("project.own.sqlPick"), PickSql);
            // the same height side by side (a ComboBox is lower than a button by itself)
            _ownSql.Height = sqlPick.Height = 34;
            _ownSql.VerticalAlignment = sqlPick.VerticalAlignment = VerticalAlignment.Center;
            _ownSql.VerticalContentAlignment = VerticalAlignment.Center;
            var sqlRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            sqlRow.Children.Add(_ownSql);
            sqlRow.Children.Add(sqlPick);

            _ownDb = new TextBox { Width = 400, HorizontalAlignment = HorizontalAlignment.Left, FlowDirection = FlowDirection.LeftToRight };
            AutomationProperties.SetName(_ownDb, I18n.T("project.own.dbName"));
            _ownDb.TextChanged += (s, e) => UpdateDbHint();
            _ownDbHint = Ui.Label("", "error small");
            _ownDbUse = Ui.Link("", () => { _ownDb.Text = _dbSuggested; });
            _ownDbName = Ui.Column(4, Ui.Label(I18n.T("project.own.dbName"), "bold"), _ownDb, _ownDbHint, _ownDbUse);

            _ownPatch = WrappingCheck();
            _ownWpUrl = WrappingCheck();

            _ownData = Ui.Column(8, Ui.Column(4, Ui.Label(I18n.T("project.own.sql"), "bold"), sqlRow), _ownDbName, Ui.Column(2, _ownPatch, _ownWpUrl));
            _own = Ui.Column(8, Ui.Section(I18n.T("project.own.files")), Ui.Label(I18n.T("project.own.hint"), "muted small"), pickers,
                _ownPath, _ownWebRoot, _ownInPlace, _ownProblem, _ownEngine, _ownData);
            _own.IsVisible = false;

            _bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 1000 };
            _step = Ui.Label("", "muted small");
            _progress = Ui.Column(6, _step, _bar);
            _progress.IsVisible = false;
            AboveButtons(_progress);
        }

        static CheckBox WrappingCheck()
        {
            return new CheckBox { Content = new TextBlock { TextWrapping = TextWrapping.Wrap }, IsChecked = true, HorizontalAlignment = HorizontalAlignment.Left };
        }

        static void SetText(CheckBox c, string text)
        {
            ((TextBlock)c.Content).Text = text;
            AutomationProperties.SetName(c, text);
        }

        // ------------------------------------------------------------------ switching the tile

        void EnterOwn()
        {
            _inOwn = true;
            _savedDb = _db.IsChecked == true;
            _savedSub = _sub.IsChecked == true;
            _own.IsVisible = true;
            _jsSection.IsVisible = false;
            _jsLink.IsVisible = true;
            // here the box stands above the database fields it switches, and the name is its own field
            _checks.Children.Remove(_db);
            _ownData.Children.Insert(0, _db);
            _db.Content = I18n.T("project.own.createDb");
            ApplySuggestedName();
            UpdateOwn();
            BringPanelIntoView();
            var _ = LoadDatabases();
        }

        void LeaveOwn()
        {
            _inOwn = false;
            _own.IsVisible = false;
            _jsSection.IsVisible = true;
            _jsLink.IsVisible = false;
            _ownData.Children.Remove(_db);
            _checks.Children.Insert(1, _db);
            _db.Content = I18n.T("project.createDb");
            Unlock();
            if (_nameSuggested != "" && _name.Text == _nameSuggested) _name.Text = "";
            SetDb(_savedDb);
            UpdateUrl();
        }

        /// <summary>On a small screen the panel starts below the fold: scroll so that it is seen.</summary>
        void BringPanelIntoView()
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_inOwn && !_running) _own.BringIntoView(); },
                Avalonia.Threading.DispatcherPriority.Background);
        }

        void ShowJavaScript()
        {
            _jsSection.IsVisible = true;
            _jsLink.IsVisible = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _jsSection.BringIntoView(), Avalonia.Threading.DispatcherPriority.Background);
        }

        /// <summary>Takes back what an in-place folder locked.</summary>
        void Unlock()
        {
            if (!_name.IsReadOnly) return;
            _name.IsReadOnly = false;
            _nameSuggested = "";
            _name.Text = _typedName ?? "";
            _sub.IsEnabled = _parent.Items.Count > 0;
            _sub.IsChecked = _savedSub;
            _parent.IsEnabled = _savedSub;
        }

        bool InPlace { get { return _inOwn && _source != null && _source.Problem == null && _source.InPlace; } }

        /// <summary>Name, only while the box is empty or still holds the last suggestion (in place: the folder's, locked).</summary>
        void ApplySuggestedName()
        {
            if (InPlace)
            {
                if (!_name.IsReadOnly)
                {
                    _savedSub = _sub.IsChecked == true;
                    _sub.IsChecked = false;
                    var typed = _name.Text ?? "";
                    _typedName = typed == "" || typed == _nameSuggested ? null : typed;
                }
                _sub.IsEnabled = false;
                _name.IsReadOnly = true;
                _nameSuggested = InPlaceName;
                _name.Text = InPlaceName;
                UpdateUrl();
                return;
            }
            Unlock();
            var wanted = _source != null && _source.Problem == null ? _source.SuggestedName ?? "" : "";
            var current = _name.Text ?? "";
            if (current == "" || current == _nameSuggested)
            {
                _nameSuggested = wanted;
                _name.Text = wanted;
            }
        }

        string InPlaceName { get { var s = _source.InPlaceSite ?? ""; return s.Substring(s.LastIndexOf('/') + 1); } }
        string InPlaceParent { get { var s = _source.InPlaceSite ?? ""; var i = s.LastIndexOf('/'); return i < 0 ? null : s.Substring(0, i); } }

        // ------------------------------------------------------------------ choosing and inspecting

        async Task Choose(Func<Window, Task<string>> pick)
        {
            var path = await pick(this);
            if (string.IsNullOrEmpty(path)) return;
            var _ = InspectAsync(path); // not awaited: the button must take a newer choice while this one is checked
        }

        async Task InspectAsync(string path)
        {
            if (_inspectCts != null) _inspectCts.Cancel();
            var cts = _inspectCts = new CancellationTokenSource();
            var seq = ++_inspectSeq;
            _source = null;
            _sourcePath = path;
            _ownSql.Items.Clear();
            _ownDbWanted = null;
            if (_inOwn) { Unlock(); ApplySuggestedName(); }
            UpdateOwn();

            var inspect = Hooks.Inspect;
            ProjectImport.Source found;
            try { found = await Task.Run(() => inspect(path, cts.Token)); }
            catch (OperationCanceledException) { if (seq == _inspectSeq) { _inspectCts = null; _sourcePath = null; UpdateOwn(); } return; }
            catch (Exception ex)
            {
                Log.Warn(path + ": " + ex.Message);
                found = new ProjectImport.Source { Path = path, Problem = ex.Message };
            }
            if (seq != _inspectSeq) return; // a newer choice is being checked
            _inspectCts = null;
            ShowSource(found);
        }

        /// <summary>Puts what Inspect found into the window.</summary>
        void ShowSource(ProjectImport.Source source)
        {
            _source = source;
            _sourcePath = source.Path;
            _ownSql.Items.Clear();
            _ownSql.Items.Add(new SqlItem { Label = I18n.T("project.own.sqlNone") });
            foreach (var c in source.SqlCandidates)
                _ownSql.Items.Add(new SqlItem { Value = c, Label = I18n.T("project.own.sqlFound", ShortName(c)) });
            // a script that uses another database: a MySQL dump is most likely not its data
            _ownSql.SelectedIndex = source.SqlCandidates.Count > 0 && !OtherEngine ? 1 : 0;
            if (_inOwn) ApplySuggestedName();
            UpdateOwn();
            if (_inOwn) BringPanelIntoView();
        }

        /// <summary>Path below the chosen folder, or the file name.</summary>
        string ShortName(string candidate)
        {
            if (_source.IsZip) return candidate;
            var root = (_source.Path ?? "").TrimEnd('\\', '/');
            if (root != "" && candidate.Length > root.Length + 1 && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return candidate.Substring(root.Length + 1).Replace('\\', '/');
            return Path.GetFileName(candidate);
        }

        async Task PickSql()
        {
            var path = await Hooks.PickSql(this);
            if (string.IsNullOrEmpty(path) || _source == null) return;
            if (!SqlImport.IsSupported(path)) { await Dialogs.Warning(this, I18n.T("sqlimp.badFile")); return; }
            var item = _ownSql.Items.Cast<SqlItem>().FirstOrDefault(i => i.Value == path);
            if (item == null) { item = new SqlItem { Value = path, Label = Path.GetFileName(path) }; _ownSql.Items.Add(item); }
            _ownSql.SelectedItem = item;
        }

        async Task LoadDatabases()
        {
            if (!Hooks.DbRunning()) { _databases = new List<string>(); UpdateDbSuggestion(); return; }
            var list = Hooks.ListDatabases;
            try { _databases = await Task.Run(() => list()) ?? new List<string>(); }
            catch (Exception ex) { Log.Warn(ex.Message); }
            UpdateDbSuggestion();
        }

        // ------------------------------------------------------------------ keeping the panel right

        bool OtherEngine { get { var e = _source == null ? "" : _source.Config.Engine ?? ""; return e != "" && e != "MySQL"; } }
        bool Usable { get { return _source != null && _source.Problem == null; } }
        string SqlValue { get { return (_ownSql.SelectedItem as SqlItem)?.Value; } }
        bool WantDb { get { return _db.IsEnabled ? _db.IsChecked == true : SqlValue != null; } }

        void SetDb(bool value)
        {
            _dbSetting = true;
            _db.IsChecked = value;
            _dbSetting = false;
        }

        void DbTicked()
        {
            if (_dbSetting || !_inOwn) return;
            _ownDbWanted = _db.IsChecked == true;
            UpdateOwn();
        }

        void UpdateOwn()
        {
            if (!_inOwn) { UpdateCreate(); return; }
            var s = _source;
            bool busy = _inspectCts != null;
            if (_sourcePath == null) _ownPath.Text = "";
            else if (busy) _ownPath.Text = _sourcePath + "  ·  " + I18n.T("project.own.counting");
            else if (Usable) _ownPath.Text = _sourcePath + "  ·  " + I18n.T("project.own.size", s.Files.ToString("N0", Culture), Ui.FormatBytes(s.Bytes));
            else _ownPath.Text = _sourcePath;
            _ownPath.IsVisible = _ownPath.Text != "";
            _ownWebRoot.IsVisible = Usable && !string.IsNullOrEmpty(s.ContentRoot);
            if (_ownWebRoot.IsVisible) _ownWebRoot.Text = I18n.T("project.own.webRoot", s.ContentRoot);
            _ownInPlace.IsVisible = Usable && s.InPlace;
            _ownProblem.IsVisible = s != null && s.Problem != null;
            _ownProblem.Text = s?.Problem ?? "";
            _ownEngine.IsVisible = Usable && OtherEngine;
            if (_ownEngine.IsVisible) _ownEngine.Text = I18n.T("project.own.engineHint", s.Config.Engine);
            _ownData.IsVisible = Usable;

            var sql = Usable ? SqlValue : null;
            _db.IsEnabled = sql == null;
            SetDb(sql != null || (_ownDbWanted ?? !OtherEngine));

            bool db = Usable && WantDb;
            _ownDbName.IsVisible = db;
            _ownPatch.IsVisible = db && s.Config.CanPatch;
            if (_ownPatch.IsVisible) SetText(_ownPatch, I18n.T("project.own.patch", s.Config.File));
            _ownWpUrl.IsVisible = db && sql != null && s.Config.Kind == "wordpress";
            if (_ownWpUrl.IsVisible) SetText(_ownWpUrl, I18n.T("project.own.wpUrl", LocalAddress()));
            UpdateDbSuggestion();
        }

        static CultureInfo Culture
        {
            get { try { return new CultureInfo(I18n.Code); } catch { return CultureInfo.CurrentCulture; } }
        }

        string LocalAddress()
        {
            var name = (_name.Text ?? "").Trim();
            var host = ProjectCreator.HostFor(name == "" ? "site" : name, InPlace ? InPlaceParent : ParentProject);
            return (Settings.Current.Ssl ? "https://" : "http://") + host;
        }

        /// <summary>
        /// The name already in the script's settings when it is usable (then renaming the project does not change it),
        /// otherwise the project's; a free variant when taken. Never written over a name the user typed.
        /// </summary>
        void UpdateDbSuggestion()
        {
            if (!_inOwn || !Usable) { UpdateDbHint(); return; }
            var wanted = _source.Config.DbName;
            if (!Database.IsValidName(wanted)) wanted = ProjectCreator.DbNameFor((_name.Text ?? "").Trim());
            var free = "";
            if (wanted != "")
            {
                try { free = Hooks.FreeDbName(wanted, _databases) ?? ""; }
                catch (Exception ex) { Log.Warn(ex.Message); free = wanted; }
            }
            var current = _ownDb.Text ?? "";
            var old = _dbSuggested;
            _dbSuggested = free;
            if (current == "" || current == old) _ownDb.Text = free;
            UpdateDbHint();
        }

        bool DbTaken(string name) { return _databases.Any(d => string.Equals(d, name, StringComparison.OrdinalIgnoreCase)); }

        void UpdateDbHint()
        {
            var name = (_ownDb.Text ?? "").Trim();
            string problem = null;
            if (name != "" && !Database.IsValidName(name)) problem = I18n.T("project.own.dbInvalid");
            else if (DbTaken(name)) problem = I18n.T("project.own.dbExists", name);
            _ownDbHint.Text = problem ?? "";
            _ownDbHint.IsVisible = problem != null;
            _ownDbUse.IsVisible = problem != null && _dbSuggested != "" && _dbSuggested != name && !DbTaken(_dbSuggested);
            if (_ownDbUse.IsVisible)
            {
                _ownDbUse.Content = I18n.T("project.own.dbUse", _dbSuggested);
                AutomationProperties.SetName(_ownDbUse, (string)_ownDbUse.Content);
            }
            UpdateCreate();
        }

        void UpdateCreate()
        {
            if (_create == null) return;
            bool idle = !_running && _cts == null; // _cts: another template is being created
            if (!_inOwn) { _create.IsEnabled = idle; return; }
            var name = (_ownDb.Text ?? "").Trim();
            bool dbOk = !(Usable && WantDb) || Database.IsValidName(name) && !DbTaken(name);
            _create.IsEnabled = idle && Usable && dbOk;
        }

        // ------------------------------------------------------------------ create

        async Task CreateOwn()
        {
            if (!Usable) return;
            var source = _source;
            var hooks = Hooks;
            string name = (_name.Text ?? "").Trim(), parent = ParentProject;
            if (source.InPlace) { name = InPlaceName; parent = InPlaceParent; }
            else
            {
                if (_sub.IsChecked == true && parent == null) { await Dialogs.Warning(this, I18n.T("project.pickParent")); return; }
                var err = ProjectCreator.ValidateName(name, parent);
                if (err != null) { await Dialogs.Warning(this, err); return; }
                var host = ProjectCreator.HostFor(name, parent);
                if (Portly.Config.Sites.IsPublicName(host) && !await Dialogs.Confirm(this, I18n.T("project.realDomain", host, host + "." + Settings.Current.Tld))) return;
                if (!source.LooksLikeSite && !await Dialogs.Confirm(this, I18n.T("project.own.noIndex"))) return;
            }

            var o = new ProjectImport.Options { Source = source, Name = name, Parent = parent };
            bool wantDb = WantDb;
            string sql = SqlValue;
            o.DbName = (_ownDb.Text ?? "").Trim();
            bool patch = _ownPatch.IsVisible && _ownPatch.IsChecked == true;
            bool wpUrl = _ownWpUrl.IsVisible && _ownWpUrl.IsChecked == true;
            string dropped = null; // a chosen SQL file that will not be imported

            var cts = _cts = new CancellationTokenSource();
            Running(true);
            ProjectImport.Result result = null;
            try
            {
                if (wantDb && !hooks.DbRunning())
                {
                    if (hooks.DbInstalled() && await Dialogs.Confirm(this, I18n.T("project.own.dbStart")))
                    {
                        Step(I18n.T("pf.startingDb"), 0, 0);
                        try { await hooks.StartDb(); }
                        catch (Exception ex) { Log.Warn(ex.Message); }
                    }
                    cts.Token.ThrowIfCancellationRequested();
                    if (hooks.DbRunning())
                    {
                        // now the existing databases can be seen: a taken name is shown before anything happens
                        await LoadDatabases();
                        if (DbTaken(o.DbName)) { await Dialogs.Warning(this, I18n.T("project.own.dbExists", o.DbName)); return; }
                    }
                    else
                    {
                        var question = I18n.T("project.mysqlOff");
                        if (sql != null) question += "\n\n" + I18n.T("project.own.sqlNotImported", Path.GetFileName(sql));
                        if (!await Dialogs.Confirm(this, question)) return;
                        wantDb = false;
                        if (sql != null) dropped = I18n.T("project.own.sqlNotImported", Path.GetFileName(sql));
                    }
                }
                o.CreateDb = wantDb;
                o.SqlFile = wantDb ? sql : null;
                if (!wantDb) o.DbName = null;
                o.PatchConfig = wantDb && patch;
                o.WpReplaceUrl = wantDb && wpUrl;

                Step(I18n.T("project.own.counting"), 0, 0);
                using (await ImportCleanup.Lock())
                {
                    var problem = await Task.Run(() => hooks.Validate(o));
                    cts.Token.ThrowIfCancellationRequested();
                    if (problem != null) { await Dialogs.Warning(this, problem); await LoadDatabases(); return; }
                    ProjectImport.ProgressHandler progress = (text, done, total) => Ui.Post(() =>
                    {
                        if (_cts == cts && !cts.IsCancellationRequested) Step(text, done, total);
                    });
                    result = await Task.Run(() => hooks.Run(o, progress, cts.Token));
                }
            }
            catch (OperationCanceledException) { _status.Text = I18n.T("project.own.cancelled"); }
            catch (Exception ex)
            {
                Log.Warn(I18n.T("project.own.failed", ex.Message));
                // also while closing: the message can say that a settings file could not be put back
                await Dialogs.Warning(this, I18n.T("project.own.failed", ex.Message));
            }
            finally
            {
                _cts = null;
                Running(false);
                if (_closeWhenDone && result == null) Close(false);
            }
            if (result == null) return;

            CreatedName = source.InPlace ? source.InPlaceSite : result.SiteName ?? (parent == null ? name : parent + "/" + name);
            var shown = result.Text ?? "";
            if (dropped != null) shown += "\n\n" + dropped;
            await new ImportResultForm(shown).ShowDialog(this);
            Close(true);
        }

        /// <summary>While the import runs the form is locked; only Cancel works.</summary>
        void Running(bool on)
        {
            _running = on;
            Body.IsEnabled = !on;
            _progress.IsVisible = on;
            if (on) { _status.Text = ""; Step("", 0, 0); }
            UpdateCreate();
        }

        void Step(string text, long done, long total)
        {
            _step.Text = text ?? "";
            _bar.IsIndeterminate = total <= 0;
            _bar.Value = total <= 0 ? 0 : Math.Min(1000, done * 1000.0 / total);
        }

        /// <summary>Closing while an import runs: cancel it and close after its clean-up.</summary>
        void ClosingOwn(WindowClosingEventArgs e)
        {
            if (!_running) return;
            // the program or the system is ending: do not hold it up
            if (e.CloseReason == WindowCloseReason.ApplicationShutdown || e.CloseReason == WindowCloseReason.OSShutdown) return;
            e.Cancel = true;
            _closeWhenDone = true;
            Step(I18n.T("dbui.cancelling"), 0, 0);
        }

        // ------------------------------------------------------------------ screen size

        /// <summary>A small screen (1366 x 768 at 150 % leaves about 470 units): the content scrolls, the buttons stay in view.</summary>
        internal static void FitToScreen(Window w)
        {
            const int titleBar = 40;
            w.Opened += (s, e) =>
            {
                var screen = w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary;
                if (screen == null) return;
                var height = screen.WorkingArea.Height / screen.Scaling - titleBar;
                if (height > 200 && height < w.MaxHeight) w.MaxHeight = height;
            };
            w.SizeChanged += (s, e) =>
            {
                var screen = w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary;
                if (screen == null) return;
                var area = screen.WorkingArea;
                int height = (int)((e.NewSize.Height + titleBar) * screen.Scaling);
                // centered on a smaller owner and growing downward: keep the title bar and the buttons on the screen
                int y = Math.Max(area.Y, Math.Min(w.Position.Y, area.Bottom - height));
                if (y != w.Position.Y) w.Position = new PixelPoint(w.Position.X, y);
            };
        }
    }

    /// <summary>What an import did, with the database details: selectable, with a Copy button.</summary>
    public class ImportResultForm : PortlyDialog
    {
        public ImportResultForm(string text) : base(I18n.T("project.ownShort"), 640)
        {
            var box = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                Text = FormKit.Newlines(text), MinHeight = 120,
            };
            AutomationProperties.SetName(box, I18n.T("project.ownShort"));
            Body.Children.Add(Ui.Label(I18n.T("project.ownShort"), "subtitle"));
            Body.Children.Add(box);
            var copy = Ui.Button(I18n.T("dbui.copy"), async () => { await Ui.Copy(this, box.Text); });
            var close = Ui.Button(I18n.T("common.close"), () => Close(), "primary");
            close.IsDefault = true;
            Buttons.Children.Add(copy);
            Buttons.Children.Add(close);
            Opened += (s, e) => close.Focus();
            NewProjectForm.FitToScreen(this);
        }

        public static Window Preview()
        {
            return new ImportResultForm(string.Join("\n", new[]
            {
                I18n.T("project.own.done", "shop", "https://shop.portly"),
                I18n.T("project.own.doneFiles", "1842"),
                I18n.T("project.own.doneDb", "shop_db"),
                "",
                I18n.T("project.own.details"),
                I18n.T("project.own.server") + ": 127.0.0.1",
                I18n.T("project.own.port") + ": 3306",
                I18n.T("project.own.db") + ": shop_db",
                I18n.T("project.own.user") + ": root",
                I18n.T("project.own.password") + ": " + I18n.T("project.own.noPassword"),
                "",
                I18n.T("project.own.patched", "wp-config.php", @"C:\Portly\backup\projects\shop\20261222-1200"),
                I18n.T("project.own.noteUrl"),
            }));
        }
    }

    /// <summary>Screenshot mode: "Portly --screenshot x.png --dialog OwnFilesPreview".</summary>
    public static class OwnFilesPreview
    {
        public static Window Preview()
        {
            var f = new NewProjectForm();
            f.Hooks.DbRunning = () => true;
            f.Hooks.ListDatabases = () => new List<string> { "shop_db" };
            f.Hooks.FreeDbName = (wanted, existing) => existing.Contains(wanted) ? wanted + "_2" : wanted;
            f.ShowPreview(new ProjectImport.Source
            {
                Path = @"C:\Users\me\Downloads\shop.zip", IsZip = true, ContentRoot = "public_html", Files = 1842, Bytes = 96L * 1024 * 1024,
                SqlCandidates = new List<string> { "shop.sql" }, SuggestedName = "shop",
                Config = new ProjectConfig { Kind = "wordpress", File = "wp-config.php", Engine = "MySQL", DbName = "shop_db", CanPatch = true },
            });
            return f;
        }
    }
}
