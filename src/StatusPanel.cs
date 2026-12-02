// ======================================================================================================================
// rgreat status panel - THE SAME FILE IN EVERY rgreat MOD THAT SHOWS THE STATE OF WEAPONS (Alternative Weapons Control, Alternative
// Damage Model). The canonical copy is src/StatusPanel.cs of https://github.com/rgreat/SeaPower.AlternativeBase ; change it there and copy it
// to the mods with tools/sync.sh, unchanged. It needs StatusHub.cs (the categories, the colours, which mod paints).
//
// What it does: draws the colours of the game's bottom panel of weapons (the selected unit's weapon entries) and of their tooltips. It has no
// logic of the state: what to draw comes ready from StatusHub (Group for an entry, Line for a system).
//  - Each mod installs it (Install) and ticks it every frame (Tick); only the copy of the mod that StatusHub.Panel names paints, the others
//    keep still (and give back what they painted). So the panel works with either mod alone and with both, and is painted once.
//  - One setting for the mods, like the language: JoinSetting(own, apply) once at start, SetSetting(on) when the user changes it in any mod
//    (AppDomain data "rgreat.status.v1.paint", bool, and its sinks "rgreat.status.v1.paintsinks", List<Action<bool>>).
//  - An entry's texts (Label, AmmoAmountText) and its tooltip's name line: the colour of StatusHub.Group(entry); 0 - the game's own colour.
//  - The tooltip: the game makes a new ToolTip at every hover (not the one in the template that a walk finds), so the class handler
//    ToolTip.Opened takes it. That handler is registered ONCE for the process (the first copy; AppDomain data "rgreat.status.v1.tipopened",
//    List<Action<object>>, every copy adds its listener): with two copies registering their own, only the first one got the events; while it is open (10 times a second) its name line is painted like the entry and every line of a system
//    (FormatBindableTextBlock, DataContext = the system) by StatusHub.Line: its colour, and its text in the last run (the state; written
//    only when it differs from what is shown, so with no provider text the game's binding stays); the game's brushes come back when it closes.
//  - No walk of the view: the entries' texts and the tooltip's lines are taken along the game's own layout (MainGameView.xaml: the
//    selection's ContentControl -> ObjectEffectors -> the ItemsControl of WeaponEntries -> its containers; the tooltip's Grid -> the
//    ItemsControl of WeaponSystems), once; each second only the references are compared (the selection, its effectors, the items) and the
//    way is followed again when one changed. A layout that differs is logged once and left uncoloured (no search). A system's Inoperable
//    change repaints its entry at once.
// ======================================================================================================================
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Noesis;

namespace Rgreat.Hub
{
    internal static class StatusPanel
    {
        const string SettingKey = "rgreat.status.v1.paint", SinksKey = "rgreat.status.v1.paintsinks", TipKey = "rgreat.status.v1.tipopened";

        static Action<string> _trace = s => { };
        static string _id;
        static bool _installed, _ok, _on;
        static Type _entryType;
        static FieldInfo _mainInstance;
        static PropertyInfo _pLabel, _pAmmoText, _pSystems, _pEffectors;
        static Type _baseVmType;
        static float _scanAt, _tipAt;

        // ------------------------------------------------------------ the shared setting

        /// <summary>The colours are on for all the mods (true until a mod joins).</summary>
        public static bool Setting() { var v = AppDomain.CurrentDomain.GetData(SettingKey); return !(v is bool) || (bool)v; }

        /// <summary>Once per mod at start: 'own' is the value in the mod's config, 'apply' stores a value there. The first mod that joins brings its value.</summary>
        public static void JoinSetting(bool own, Action<bool> apply)
        {
            lock (typeof(object))
            {
                var sinks = AppDomain.CurrentDomain.GetData(SinksKey) as List<Action<bool>>;
                if (sinks == null) { sinks = new List<Action<bool>>(); AppDomain.CurrentDomain.SetData(SinksKey, sinks); }
                if (apply != null) sinks.Add(apply);
                var v = AppDomain.CurrentDomain.GetData(SettingKey);
                if (!(v is bool)) { AppDomain.CurrentDomain.SetData(SettingKey, own); return; }
                if ((bool)v != own && apply != null) { try { apply((bool)v); } catch (Exception e) { _trace("StatusPanel setting: " + e.Message); } }
            }
        }

        /// <summary>The user changed the setting in a mod: every mod stores it (nothing happens when it is the value already).</summary>
        public static void SetSetting(bool on)
        {
            var v = AppDomain.CurrentDomain.GetData(SettingKey);
            if (v is bool && (bool)v == on) return;
            AppDomain.CurrentDomain.SetData(SettingKey, on);
            var sinks = AppDomain.CurrentDomain.GetData(SinksKey) as List<Action<bool>>;
            if (sinks == null) return;
            foreach (var s in sinks.ToArray()) { try { s(on); } catch (Exception e) { _trace("StatusPanel setting: " + e.Message); } }
        }

        // ------------------------------------------------------------ install, tick

        /// <summary>Once per mod, with the game's assembly: 'order' as in the settings hub (20 Weapons Control, 30 Damage Model), 'active': the mod is ticked.</summary>
        public static void Install(Assembly game, string id, int order, Func<bool> active, Action<string> trace)
        {
            if (_installed) return;
            _installed = true; _id = id;
            if (trace != null) _trace = trace;
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _entryType = game.GetType("SeapowerUI.ViewModels.WeaponEntry");
                var main = game.GetType("SeapowerUI.MainGameView") ?? FindType(game, "MainGameView");
                if (_entryType == null) _entryType = FindType(game, "WeaponEntry");
                _mainInstance = main == null ? null : main.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (_entryType != null)
                {
                    _pLabel = _entryType.GetProperty("Label", all);
                    _pAmmoText = _entryType.GetProperty("AmmoAmountText", all);
                    _pSystems = _entryType.GetProperty("WeaponSystems", all);
                }
                _baseVmType = game.GetType("SeapowerUI.ViewModels.ObjectBaseViewModel") ?? FindType(game, "ObjectBaseViewModel");
                _pEffectors = _baseVmType == null ? null : _baseVmType.GetProperty("ObjectEffectors", all);
                _ok = _mainInstance != null && _pLabel != null && _pAmmoText != null && _pSystems != null && _pEffectors != null;
                if (!_ok) { _trace("StatusPanel: game members not found, the bottom panel is not coloured"); return; }
                StatusHub.ClaimPanel(id, order, active);
                lock (typeof(object))
                {
                    var listeners = AppDomain.CurrentDomain.GetData(TipKey) as List<Action<object>>;
                    if (listeners == null)
                    {
                        listeners = new List<Action<object>>();
                        AppDomain.CurrentDomain.SetData(TipKey, listeners);
                        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler(Dispatch));
                        StatusHub.Log("ToolTip.Opened handler registered by " + id);
                    }
                    listeners.Add(OnTipOpened);
                }
            }
            catch (Exception e) { _ok = false; _trace("StatusPanel.Install: " + e.Message); }
        }

        static Type FindType(Assembly a, string name)
        {
            try { foreach (var t in a.GetTypes()) if (t.Name == name) return t; } catch { }
            return null;
        }

        /// <summary>The game's main view; null while it is not there.</summary>
        public static FrameworkElement Root() { try { return _ok ? _mainInstance.GetValue(null) as FrameworkElement : null; } catch { return null; } }

        /// <summary>True while this mod's copy paints the panel.</summary>
        public static bool Painting { get { return _on; } }

        /// <summary>Every frame. 'enabled': the mod's own state (ticked in the Mods menu); the copy paints only when StatusHub names this mod.</summary>
        public static void Tick(float now, bool enabled)
        {
            if (!_ok) return;
            bool want = enabled && Setting() && StatusHub.Panel(_id);
            if (want != _on)
            {
                _on = want;
                if (!want) ClearAll();
                _scanAt = 0f;
                _trace("StatusPanel: " + (want ? "paints the bottom panel" : "does not paint the bottom panel"));
            }
            if (!_on) return;
            try
            {
                if (now >= _scanAt) { _scanAt = now + 1f; Rescan(); }
                if (now >= _tipAt) { _tipAt = now + 0.1f; TipTick(); }
            }
            catch (Exception e) { _trace("StatusPanel.Tick: " + e.Message); }
        }

        // ------------------------------------------------------------ colours

        static readonly Dictionary<uint, Brush> Brushes = new Dictionary<uint, Brush>();

        /// <summary>One brush per colour (every new SolidColorBrush is a native Noesis object); null for 0.</summary>
        static Brush BrushFor(uint argb)
        {
            if (argb == 0) return null;
            Brush b;
            if (!Brushes.TryGetValue(argb, out b)) Brushes[argb] = b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            return b;
        }

        static Dictionary<object, Brush> _pass;   // during a Rescan only: an entry's brush once for its label and its ammo text

        static Brush EntryBrush(object entry)
        {
            Brush b;
            if (_pass != null && _pass.TryGetValue(entry, out b)) return b;
            int c; uint argb;
            StatusHub.Group(entry, out c, out argb);
            b = BrushFor(argb);
            if (_pass != null) _pass[entry] = b;
            return b;
        }

        // ------------------------------------------------------------ the entries' texts

        static readonly List<TextBlock> Texts = new List<TextBlock>();
        static readonly HashSet<TextBlock> Colored = new HashSet<TextBlock>();
        static readonly Dictionary<object, List<IDisposable>> Subs = new Dictionary<object, List<IDisposable>>();
        static int _lastCount = -1;

        static object EntryOf(TextBlock tb)
        {
            object dc = null;
            try { dc = tb.DataContext; } catch { }
            return dc != null && _entryType.IsInstanceOfType(dc) ? dc : null;
        }

        /// <summary>The label or the ammo count of an entry (other texts of the button keep the game's colour).</summary>
        static bool IsEntryText(TextBlock tb, object entry)
        {
            string text = tb.Text;
            return !string.IsNullOrEmpty(text) && (text == (string)_pLabel.GetValue(entry, null) || text == (string)_pAmmoText.GetValue(entry, null));
        }

        // The way to the entries, by the game's MainGameView.xaml (beta 261130), no walk of the view:
        //   MainGameView (UserControl) .Content Grid -> the ContentControl of Grid.Row 2, Column 0 (Content = SelectedViewModel.Value: the
        //   selected unit's ObjectBaseViewModel; found once per view) -> down its template to the Grid of the ObjectBaseViewModel template ->
        //   its child ContentControl with Content = ObjectEffectors -> down to the ItemsControl of WeaponEntries -> per item its container
        //   (ContainerFromIndex) -> the template Grid -> its Button -> Button.Content Grid -> its first Grid -> the TextBlocks of
        //   AmmoAmountText (column 1) and Label (column 3).
        // Each second only the references are compared (the selection, the effectors, the items); the way is followed again only when one changed.
        static FrameworkElement _hostRoot;
        static ContentControl _host;
        static object _hostVm, _effVm;
        static ItemsControl _ic;
        static readonly List<object> _items = new List<object>();
        static bool _complete, _pathLogged;

        /// <summary>The first visual descendant along single children (a template: ContentControl -> ContentPresenter -> its root) that fits.</summary>
        static T Down<T>(DependencyObject from, Func<T, bool> fits, int depth = 6) where T : class
        {
            for (var e = from; e != null && depth-- >= 0; )
            {
                var t = e as T;
                if (t != null && !ReferenceEquals(e, from) && (fits == null || fits(t))) return t;
                int n; try { n = VisualTreeHelper.GetChildrenCount(e); } catch { n = 0; }
                if (n < 1) return null;
                e = VisualTreeHelper.GetChild(e, 0);
            }
            return null;
        }

        static void PathLost(string where)
        {
            if (_pathLogged) return;
            _pathLogged = true;
            _trace("StatusPanel: the bottom panel's layout differs from the game's MainGameView.xaml (" + where + "): not coloured");
            StatusHub.Log("bottom panel: the game's layout changed (" + where + "), the weapons are not coloured");
        }

        /// <summary>The ContentControl of the selected unit: in the Grid of the view's x:Name BackgroundRectangle (the bottom bar's background,
        /// its sibling), row 2, column 0; the view's own content Grid when the name is not there (found once per view).</summary>
        static ContentControl Host(FrameworkElement root)
        {
            if (ReferenceEquals(root, _hostRoot) && _host != null) return _host;
            if (!ReferenceEquals(root, _hostRoot)) { _hostRoot = root; _hostTries = 0; }
            _host = null;
            Panel grid = null;
            object bg = null;
            try { bg = root.FindName("BackgroundRectangle"); } catch { }
            var bgEl = bg as FrameworkElement;
            if (bgEl != null) grid = bgEl.Parent as Panel;
            if (grid == null) { var uc = root as UserControl; grid = uc == null ? null : uc.Content as Panel; }
            if (grid != null)
                foreach (var c in grid.Children)
                {
                    var cc = c as ContentControl;
                    if (cc != null && Grid.GetRow(cc) == 2 && Grid.GetColumn(cc) == 0) { _host = cc; break; }
                }
            if (_host == null && ++_hostTries == 5) PathLost("no ContentControl of the selection; " + Describe(root, bgEl, grid));   // after 5 s: the view may still be building
            return _host;
        }

        static int _hostTries;

        /// <summary>For the log when the way is lost: what the view holds where the way goes.</summary>
        static string Describe(FrameworkElement root, FrameworkElement bg, Panel grid)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("view ").Append(root.GetType().Name);
            var uc = root as UserControl;
            sb.Append(", content ").Append(uc == null || uc.Content == null ? "none" : uc.Content.GetType().Name);
            sb.Append(", BackgroundRectangle ").Append(bg == null ? "not found" : "in " + (bg.Parent == null ? "nothing" : bg.Parent.GetType().Name));
            if (grid != null)
            {
                sb.Append(", its children:");
                int n = 0;
                foreach (var c in grid.Children)
                {
                    var fe = c as FrameworkElement;
                    if (fe == null) continue;
                    if (++n > 40) { sb.Append(" ..."); break; }
                    sb.Append(' ').Append(fe.GetType().Name).Append('[').Append(Grid.GetRow(fe)).Append(',').Append(Grid.GetColumn(fe)).Append(']');
                }
            }
            return sb.ToString();
        }

        /// <summary>Once a second: the entries' texts are kept up to date by references (no walk) and painted.</summary>
        static void Rescan()
        {
            var root = Root();
            if (root == null) { if (Texts.Count > 0 || Subs.Count > 0) ClearAll(); _hostRoot = null; _host = null; return; }   // the game's view is gone (back to the menu)
            var host = Host(root);
            if (host == null) return;
            object vm = host.Content;
            object eff = vm != null && _baseVmType != null && _baseVmType.IsInstanceOfType(vm) && _pEffectors != null ? _pEffectors.GetValue(vm, null) : null;
            bool same = _complete && ReferenceEquals(vm, _hostVm) && ReferenceEquals(eff, _effVm) && _ic != null && SameItems(_ic);
            if (!same) Locate(host, vm, eff);
            _pass = new Dictionary<object, Brush>();
            try { foreach (var tb in Texts) Paint(tb); }
            finally { _pass = null; }
        }

        static bool SameItems(ItemsControl ic)
        {
            var items = ic.Items;
            if (items == null || items.Count != _items.Count) return false;
            for (int i = 0; i < _items.Count; i++) if (!ReferenceEquals(items[i], _items[i])) return false;
            return true;
        }

        /// <summary>The way from the selection to the entries' texts is followed (the selection, its weapons or the containers changed).</summary>
        static void Locate(ContentControl host, object vm, object eff)
        {
            _hostVm = vm; _effVm = eff; _ic = null; _items.Clear(); _complete = false;
            var found = new List<TextBlock>();
            if (eff != null)
            {
                var top = Down<Grid>(host, g => ReferenceEquals(g.DataContext, vm));
                ContentControl effCc = null;
                if (top != null) foreach (var c in top.Children) { var cc = c as ContentControl; if (cc != null && ReferenceEquals(cc.Content, eff)) { effCc = cc; break; } }
                _ic = effCc == null ? null : Down<ItemsControl>(effCc, null);
                if (_ic != null)
                {
                    var items = _ic.Items;
                    int n = items == null ? 0 : items.Count;
                    var gen = _ic.ItemContainerGenerator;
                    bool all = true;
                    for (int i = 0; i < n; i++)
                    {
                        var item = items[i];
                        _items.Add(item);
                        if (item == null || !_entryType.IsInstanceOfType(item)) continue;   // a sonobuoy entry has its own template
                        var cont = gen == null ? null : gen.ContainerFromIndex(i);
                        if (cont == null) { all = false; continue; }   // not made yet: the next second
                        int before = found.Count;
                        EntryTexts(cont, item, found);
                        if (found.Count == before) all = false;
                    }
                    _complete = all;
                }
                else if (top != null && VisualTreeHelper.GetChildrenCount(host) > 0) PathLost(effCc == null ? "no ContentControl of ObjectEffectors" : "no ItemsControl of WeaponEntries");
                // top == null: the selection's template is not made yet (the next second)
            }
            else _complete = true;   // no unit of the player selected (or a contact): nothing to colour until the selection changes
            foreach (var tb in new List<TextBlock>(Colored))   // the painted texts gone from the panel get the game's colour back
                if (!found.Contains(tb)) { Colored.Remove(tb); try { tb.ClearValue(TextBlock.ForegroundProperty); } catch { } }
            var live = new HashSet<object>();
            foreach (var tb in found) { var en = EntryOf(tb); if (en != null) live.Add(en); }
            foreach (var en in new List<object>(Subs.Keys))
                if (!live.Contains(en)) { foreach (var d in Subs[en]) try { d.Dispose(); } catch { } Subs.Remove(en); }
            Texts.Clear(); Texts.AddRange(found);
            foreach (var en in live) Watch(en);
            if (Texts.Count != _lastCount) { _lastCount = Texts.Count; _trace("StatusPanel: " + Texts.Count + " weapon texts on the bottom panel"); }
        }

        /// <summary>An entry's container: its template Grid -> Button -> Button.Content Grid -> first Grid -> the ammo count and label TextBlocks.</summary>
        static void EntryTexts(DependencyObject container, object entry, List<TextBlock> found)
        {
            var g = Down<Grid>(container, null);
            Button btn = null;
            if (g != null) foreach (var c in g.Children) { btn = c as Button; if (btn != null) break; }
            var content = btn == null ? null : btn.Content as Grid;
            Grid inner = null;
            if (content != null) foreach (var c in content.Children) { inner = c as Grid; if (inner != null) break; }
            if (inner == null) { PathLost("no texts in a weapon entry"); return; }
            foreach (var c in inner.Children)
            {
                var tb = c as TextBlock;
                if (tb != null && ReferenceEquals(EntryOf(tb), entry) && IsEntryText(tb, entry)) found.Add(tb);
            }
        }

        /// <summary>An entry's systems are watched (their Inoperable flag): the entry is repainted the moment a weapon is lost or repaired.</summary>
        static void Watch(object entry)
        {
            if (Subs.ContainsKey(entry)) return;
            var list = new List<IDisposable>();
            Subs[entry] = list;
            var systems = _pSystems.GetValue(entry, null) as IEnumerable;
            if (systems == null) return;
            foreach (var s in systems)
            {
                var rp = s == null ? null : StatusHub.Member(s, "Inoperable") as IObservable<bool>;
                if (rp == null) continue;
                _watching = true;
                try { list.Add(rp.Subscribe(new Changed(entry))); } catch (Exception e) { _trace("StatusPanel.Subscribe: " + e.Message); }
                finally { _watching = false; }
            }
        }

        static bool _watching;

        sealed class Changed : IObserver<bool>
        {
            readonly WeakReference _entry;
            public Changed(object entry) { _entry = new WeakReference(entry); }
            public void OnNext(bool value)
            {
                var entry = _entry.Target;
                if (entry == null || !_on || _watching) return;   // the current value sent at subscribing: the Rescan paints right after
                try { foreach (var tb in Texts.ToArray()) if (ReferenceEquals(EntryOf(tb), entry)) Paint(tb); }
                catch (Exception e) { _trace("StatusPanel.Changed: " + e.Message); }
            }
            public void OnError(Exception error) { }
            public void OnCompleted() { }
        }

        static void Paint(TextBlock tb)
        {
            var entry = EntryOf(tb);
            if (entry == null || !IsEntryText(tb, entry)) return;
            var want = EntryBrush(entry);
            if (want == null)
            {
                if (Colored.Remove(tb)) tb.ClearValue(TextBlock.ForegroundProperty);
            }
            else
            {
                if (!ReferenceEquals(tb.Foreground, want)) tb.Foreground = want;
                Colored.Add(tb);
            }
        }

        static void ClearAll()
        {
            foreach (var tb in Colored) try { tb.ClearValue(TextBlock.ForegroundProperty); } catch { }
            Colored.Clear();
            foreach (var t in Tips) { try { RestoreTip(t); } catch { } Forget(t); }
            Tips.Clear(); Orig.Clear();
            foreach (var l in Subs.Values) foreach (var d in l) try { d.Dispose(); } catch { }
            Subs.Clear();
            Texts.Clear(); _lastCount = -1;
            _hostVm = _effVm = null; _ic = null; _items.Clear(); _complete = false;
        }

        // ------------------------------------------------------------ the tooltip of an entry

        sealed class Tip
        {
            public WeakReference Entry, Tool;
            public int ClosedTicks;
            public readonly List<object> Painted = new List<object>();   // TextBlocks and Runs painted now
            public TextBlock Name;                                        // the name line (row 0)
            public readonly List<TextBlock> Lines = new List<TextBlock>();   // the lines of the systems, found once
            public bool Done;
        }
        static readonly List<Tip> Tips = new List<Tip>();
        static readonly Dictionary<object, Brush> Orig = new Dictionary<object, Brush>();
        static int _openedLogs, _linesLogs;

        static bool _dispatchLogged;

        /// <summary>The one class handler of the process: every copy's listener gets the opened ToolTip.</summary>
        static void Dispatch(object sender, RoutedEventArgs e)
        {
            var listeners = AppDomain.CurrentDomain.GetData(TipKey) as List<Action<object>>;
            if (listeners == null) return;
            if (!_dispatchLogged) { _dispatchLogged = true; StatusHub.Log("the first ToolTip opened: " + listeners.Count + " listener(s)"); }
            foreach (var l in listeners.ToArray()) { try { l(sender); } catch { } }
        }

        /// <summary>Any ToolTip of the game opened: the one of a weapon entry (its PlacementTarget's DataContext) is taken while it is open.</summary>
        static void OnTipOpened(object sender)
        {
            if (!_on) return;
            try
            {
                var tt = sender as ToolTip;
                if (tt == null) return;
                object dc = null;
                var target = tt.PlacementTarget as FrameworkElement;
                if (target != null) dc = target.DataContext;
                var content = tt.Content as FrameworkElement;
                if (dc == null && content != null) dc = content.DataContext;
                if (dc == null || !_entryType.IsInstanceOfType(dc)) return;
                foreach (var t in Tips) if (ReferenceEquals(t.Tool.Target, tt)) return;
                Tips.Add(new Tip { Entry = new WeakReference(dc), Tool = new WeakReference(tt) });
                if (_openedLogs++ < 3) _trace("StatusPanel: a weapon tooltip opened (" + Tips.Count + " open)");
            }
            catch (Exception ex) { _trace("StatusPanel.OnTipOpened: " + ex.Message); }
        }

        /// <summary>Ten times a second: an open tooltip is painted (its lines of the systems exist only once it is shown), a closed one gives the colours back and is dropped.</summary>
        static void TipTick()
        {
            for (int i = Tips.Count - 1; i >= 0; i--)
            {
                var t = Tips[i];
                var entry = t.Entry.Target; var tool = t.Tool.Target as ToolTip;
                if (entry == null || tool == null) { Forget(t); Tips.RemoveAt(i); continue; }
                try
                {
                    if (tool.IsOpen) { t.ClosedTicks = 0; PaintTip(t, entry, tool); }
                    else
                    {
                        if (t.Painted.Count > 0) RestoreTip(t);
                        if (++t.ClosedTicks > 3) Tips.RemoveAt(i);
                    }
                }
                catch (Exception e) { _trace("StatusPanel.TipTick: " + e.Message); }
            }
        }

        static Type _lineType;

        /// <summary>A line of a system in the tooltip: the game's FormatBindableTextBlock (its type found once).</summary>
        static bool IsLine(TextBlock tb)
        {
            var t = tb.GetType();
            if (_lineType != null) return t == _lineType;
            if (t.Name != "FormatBindableTextBlock") return false;
            _lineType = t;
            return true;
        }

        /// <summary>The tooltip's lines, by the game's MainGameView.xaml (no walk): its content Grid -> the name TextBlock (row 0) and the
        /// ItemsControl of WeaponSystems (row 5) -> per system its container -> the FormatBindableTextBlock. Taken once; again only while
        /// some containers are not made yet (the first ticks after it opens).</summary>
        static void FindTipLines(Tip tip, ToolTip tool)
        {
            var root = tool.Content as Grid;
            if (root == null) { TipLost("its content is not a Grid"); tip.Done = true; return; }
            ItemsControl ic = null;
            foreach (var c in root.Children)
            {
                var tb = c as TextBlock;
                if (tb != null && Grid.GetRow(tb) == 0 && tip.Name == null) tip.Name = tb;
                var i2 = c as ItemsControl;
                if (i2 != null && Grid.GetRow(i2) == 5) ic = i2;
            }
            if (ic == null) { TipLost("no ItemsControl of WeaponSystems"); tip.Done = true; return; }
            var items = ic.Items;
            int n = items == null ? 0 : items.Count;
            var gen = ic.ItemContainerGenerator;
            tip.Lines.Clear();
            for (int i = 0; i < n; i++)
            {
                var cont = gen == null ? null : gen.ContainerFromIndex(i);
                var line = cont == null ? null : Down<TextBlock>(cont, IsLine);
                if (line != null) tip.Lines.Add(line);
            }
            tip.Done = tip.Lines.Count == n;
            if (tip.Done && _linesLogs++ < 2) _trace("StatusPanel: tooltip with " + n + " system lines");
        }

        static bool _tipLogged;
        static void TipLost(string where)
        {
            if (_tipLogged) return;
            _tipLogged = true;
            _trace("StatusPanel: the weapon tooltip's layout differs from the game's MainGameView.xaml (" + where + "): its lines are not coloured");
        }

        static void PaintTip(Tip tip, object entry, ToolTip tool)
        {
            if (!tip.Done) FindTipLines(tip, tool);
            if (tip.Name != null) SetBrush(tip, tip.Name, EntryBrush(entry));   // the name line: as the entry
            foreach (var tb in tip.Lines)
            {
                int c; uint argb; string text; bool own;
                StatusHub.Line(tb.DataContext, out c, out argb, out text, out own);
                Brush b = BrushFor(argb);
                SetBrush(tip, tb, b);
                Run last = null;
                foreach (var inl in tb.Inlines) { var r = inl as Run; if (r != null) { SetBrush(tip, r, b); last = r; } }
                if (own && last != null && last.Text != text) last.Text = text;   // only a provider's own text: the game's stays bound (the tooltip is made anew at every hover: nothing to put back)
            }
        }

        /// <summary>Paints a text block or a run; null puts back what it had before the first painting.</summary>
        static void SetBrush(Tip tip, object el, Brush want)
        {
            var tb = el as TextBlock; var run = el as Run;
            if (want == null)
            {
                Brush o;
                if (Orig.TryGetValue(el, out o))
                {
                    if (tb != null) tb.Foreground = o; else if (run != null) run.Foreground = o;
                    Orig.Remove(el); tip.Painted.Remove(el);
                }
                return;
            }
            Brush cur = tb != null ? tb.Foreground : run != null ? run.Foreground : null;
            if (ReferenceEquals(cur, want)) return;
            if (!Orig.ContainsKey(el)) { Orig[el] = cur; tip.Painted.Add(el); }
            if (tb != null) tb.Foreground = want; else if (run != null) run.Foreground = want;
        }

        /// <summary>A tooltip gone without a close: what it painted leaves the table of the original brushes (no more references to it).</summary>
        static void Forget(Tip tip)
        {
            foreach (var el in tip.Painted) Orig.Remove(el);
            tip.Painted.Clear();
            tip.Lines.Clear(); tip.Name = null;
        }

        static void RestoreTip(Tip tip)
        {
            foreach (var el in tip.Painted.ToArray())
            {
                try
                {
                    Brush o;
                    if (!Orig.TryGetValue(el, out o)) continue;
                    var tb = el as TextBlock; var run = el as Run;
                    if (tb != null) tb.Foreground = o; else if (run != null) run.Foreground = o;
                    Orig.Remove(el);
                }
                catch { }
            }
            tip.Painted.Clear();
        }
    }
}
