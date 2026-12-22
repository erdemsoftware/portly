using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Portly.Core;
using Portly.Desktop.UI;
using Portly.Services;
using Portly.Tools;

namespace Portly.Desktop.Forms
{
    /// <summary>New project: name + a template picked from tiles (PHP and JavaScript).</summary>
    public partial class NewProjectForm : PortlyDialog
    {
        readonly TextBox _name;
        readonly CheckBox _db, _open, _wpFull, _sub;
        readonly ComboBox _parent;
        readonly TextBlock _status, _url;
        readonly Button _create, _cancel;
        readonly List<Button> _tiles = new List<Button>();
        readonly Dictionary<string, IBrush> _tileColors = new Dictionary<string, IBrush>();
        string _template = "blank";
        CancellationTokenSource _cts;

        public string CreatedName { get; private set; }
        public bool OpenAfter { get { return _open.IsChecked == true; } }

        /// <summary>Shows the dialog; returns the form when a project was created (read CreatedName / OpenAfter), otherwise null.</summary>
        public static async Task<NewProjectForm> Ask(Window owner, string template = null, string parent = null)
        {
            var f = new NewProjectForm(template, parent);
            return await f.ShowDialog<bool>(owner) ? f : null;
        }

        /// <param name="parent">Opened from a project's "Add sub-project": that project is already picked.</param>
        public NewProjectForm(string template = null, string parent = null) : base(I18n.T("project.title"), 640)
        {
            _name = new TextBox { Width = 400, HorizontalAlignment = HorizontalAlignment.Left };
            _url = Ui.Label(" ", "muted small");
            _name.TextChanged += (s, e) => { UpdateUrl(); if (_inOwn) UpdateOwn(); };
            Body.Children.Add(Ui.Label(I18n.T("project.title"), "title"));
            Body.Children.Add(Ui.Column(4, Ui.Label(I18n.T("project.name"), "bold"), _name, _url));

            // sub-project: created in its own folder inside the chosen project (name.parent.tld)
            _sub = new CheckBox { Content = I18n.T("project.isSub") };
            _parent = new ComboBox { Width = 400, HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false, Margin = new Thickness(20, 0, 0, 0) };
            foreach (var p in Portly.Config.Sites.Scan().Where(x => x.Name.IndexOf('/') < 0 && x.Valid && !x.Archived).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                _parent.Items.Add(p.Name);
            if (_parent.Items.Count == 0) _sub.IsEnabled = false;
            else _parent.SelectedIndex = 0;
            if (parent != null && _parent.Items.Contains(parent))
            {
                _parent.SelectedItem = parent;
                _sub.IsChecked = true;
                _parent.IsEnabled = true;
            }
            _sub.IsCheckedChanged += (s, e) => { _parent.IsEnabled = _sub.IsChecked == true; UpdateUrl(); if (_inOwn) UpdateOwn(); };
            _parent.SelectionChanged += (s, e) => { UpdateUrl(); if (_inOwn) UpdateOwn(); };
            Body.Children.Add(Ui.Column(6, _sub, _parent));

            var php = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, MaxWidth = 600, HorizontalAlignment = HorizontalAlignment.Left };
            php.Children.Add(TemplateTile("blank", I18n.T("project.blankShort"), Ui.Gray));
            var own = TemplateTile(Own, I18n.T("project.ownShort"), UI.Theme.Current.Accent);
            // a longer name than the others: as wide as its text, in every language
            own.Width = double.NaN;
            own.MinWidth = 112;
            own.Padding = new Thickness(12, 0);
            php.Children.Add(own);
            php.Children.Add(TemplateTile("wordpress", "WordPress", Color.Parse("#21759B")));
            foreach (var tt in ProjectCreator.TerminalTemplates.Where(x => x.Item3 == "composer"))
                php.Children.Add(TemplateTile(tt.Item1, tt.Item2, Brand(tt.Item1)));
            // "My own files" hides the JavaScript tiles to make room; this link beside the PHP heading brings them back
            _jsLink = Ui.Link("JavaScript (Node.js)  \u25BE", ShowJavaScript);
            _jsLink.HorizontalAlignment = HorizontalAlignment.Right;
            _jsLink.FontSize = 11 * UI.Theme.FontScale;
            _jsLink.IsVisible = false;
            Avalonia.Automation.AutomationProperties.SetName(_jsLink, "JavaScript (Node.js)");
            var phpHead = new Grid { MaxWidth = 592, Children = { Ui.Section("PHP"), _jsLink } };
            Body.Children.Add(Ui.Column(6, phpHead, php));
            var js = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, MaxWidth = 600, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var tt in ProjectCreator.TerminalTemplates.Where(x => x.Item3 == "node"))
                js.Children.Add(TemplateTile(tt.Item1, tt.Item2, Brand(tt.Item1)));
            // a product name, not Turkish text: upper case without the UI language (no dotted capital I)
            _jsSection = Ui.Column(6, Ui.Label("JavaScript (Node.js)".ToUpperInvariant(), "section"), js);
            Body.Children.Add(_jsSection);
            BuildOwnPanel();
            Body.Children.Add(_own);

            _wpFull = new CheckBox { Content = I18n.T("project.wpFull"), IsChecked = true };
            _db = new CheckBox { Content = I18n.T("project.createDb"), IsChecked = true };
            _open = new CheckBox { Content = I18n.T("project.openAfter"), IsChecked = true };
            _checks = Ui.Column(2, _wpFull, _db, _open);
            Body.Children.Add(_checks);
            _db.IsCheckedChanged += (s, e) => DbTicked();

            _status = Ui.Label("", "muted");
            Body.Children.Add(_status);

            _create = Ui.Button(I18n.T("project.create"), Create, "primary", "plus");
            _create.IsDefault = true;
            _cancel = Ui.Button(I18n.T("common.cancel"), () =>
            {
                if (_cts == null) { Close(false); return; }
                _cts.Cancel();
                if (_running) Step(I18n.T("dbui.cancelling"), 0, 0);
            });
            Buttons.Children.Add(_create);
            Buttons.Children.Add(_cancel);
            Closing += (s, e) => { if (_cts != null) _cts.Cancel(); ClosingOwn(e); };
            Closed += (s, e) => { if (_inspectCts != null) _inspectCts.Cancel(); };
            MaxHeight = 940;   // "My own files" is taller than the other choices; a smaller screen caps it below
            FitToScreen(this);

            Select(template ?? "blank");
            UpdateUrl();
        }

        static Color Brand(string key)
        {
            switch (key)
            {
                case "laravel": return Color.Parse("#FF2D20");
                case "symfony": return Colors.Black;
                case "codeigniter": return Color.Parse("#DD4814");
                case "cakephp": return Color.Parse("#D33C43");
                case "drupal": return Color.Parse("#0678BE");
                case "vue": return Color.Parse("#42B883");
                case "react": return Color.Parse("#149ECA");
                case "svelte": return Color.Parse("#FF3E00");
                case "nuxt": return Color.Parse("#00DC82");
                case "next": return Colors.Black;
                case "angular": return Color.Parse("#DD0031");
                case "astro": return Color.Parse("#BC52EE");
                default: return UI.Theme.Current.Accent;
            }
        }

        Button TemplateTile(string key, string text, Color color) { return TemplateTile(key, text, new SolidColorBrush(color)); }

        /// <summary>112 x 40 outlined button; the chosen template is filled with its brand color (as in the Windows app).</summary>
        Button TemplateTile(string key, string text, IBrush color)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                Width = 112, Height = 40, Padding = new Thickness(6, 0), Tag = key,
            };
            b.Classes.Add("bold");
            Avalonia.Automation.AutomationProperties.SetName(b, text);
            b.Click += (s, e) => Select(key);
            _tiles.Add(b);
            _tileColors[key] = color;
            return b;
        }

        void Select(string key)
        {
            if (_template == Own && key != Own) LeaveOwn();
            bool enterOwn = key == Own && _template != Own;
            _template = key;
            foreach (var b in _tiles)
            {
                bool on = (string)b.Tag == key;
                b.Classes.Set("picked", on);
                if (on) { b.Background = _tileColors[key]; b.Foreground = Brushes.White; b.BorderThickness = new Thickness(0); }
                else { b.ClearValue(Button.BackgroundProperty); b.ClearValue(Button.ForegroundProperty); b.ClearValue(Button.BorderThicknessProperty); }
            }
            var tt = ProjectCreator.TerminalTemplate(key);
            _wpFull.IsVisible = key == "wordpress";
            _db.IsEnabled = tt == null || tt.Item3 == "composer";
            _status.Text = tt != null && tt.Item3 == "node" ? I18n.T("project.nodeHint") : "";
            if (enterOwn) EnterOwn();
            else UpdateOwn();
        }

        void UpdateUrl()
        {
            var n = (_name.Text ?? "").Trim();
            var s = Settings.Current;
            _url.Text = n == "" ? I18n.T("project.urlHint", s.Tld) : (s.Ssl ? "https://" : "http://") + ProjectCreator.HostFor(n, InPlace ? InPlaceParent : ParentProject);
            _url.Foreground = n == "" || Portly.Config.Sites.IsValidName(n) ? Ui.Muted : Ui.Red;
        }

        /// <summary>The chosen main project when "This is a sub-project" is ticked, otherwise null.</summary>
        string ParentProject { get { return _sub != null && _sub.IsChecked == true ? _parent.SelectedItem as string : null; } }

        async Task Create()
        {
            if (_template == Own) { await CreateOwn(); return; }
            var name = (_name.Text ?? "").Trim();
            var parent = ParentProject;
            if (_sub.IsChecked == true && parent == null) { await Dialogs.Warning(this, I18n.T("project.pickParent")); return; }
            var err = ProjectCreator.ValidateName(name, parent);
            if (err != null) { await Dialogs.Warning(this, err); return; }
            // a real domain: this PC will open the local copy instead of the live site (until it is switched on the card)
            var host = ProjectCreator.HostFor(name, parent);
            if (Portly.Config.Sites.IsPublicName(host) && !await Dialogs.Confirm(this, I18n.T("project.realDomain", host, host + "." + Settings.Current.Tld))) return;
            var template = _template;
            bool wantDb = _db.IsEnabled && _db.IsChecked == true;
            if (wantDb && ServiceManager.MySql.State != ServiceState.Running)
            {
                if (!await Dialogs.Confirm(this, I18n.T("project.mysqlOff"))) return;
                wantDb = false;
            }
            _create.IsEnabled = false;
            _cts = new CancellationTokenSource();
            try
            {
                var msg = await ProjectCreator.CreateAsync(name, template, wantDb, _wpFull.IsVisible && _wpFull.IsChecked == true, parent, s => Ui.Post(() => _status.Text = s), _cts.Token);
                CreatedName = parent == null ? name : parent + "/" + name;
                _cts = null;
                await Dialogs.Info(this, msg);
                Close(true);
            }
            catch (OperationCanceledException) { _status.Text = I18n.T("pkg.cancelled"); }
            catch (Exception ex) { await Dialogs.Warning(this, ex.Message); }
            finally
            {
                _cts = null;
                UpdateCreate();
            }
        }

        public static Window Preview()
        {
            var f = new NewProjectForm("laravel");
            f._name.Text = "blog";
            return f;
        }

        /// <summary>The "My own files" state without a disk or a database (screenshots).</summary>
        internal void ShowPreview(ProjectImport.Source source)
        {
            Select(Own);
            ShowSource(source);
        }
    }
}
