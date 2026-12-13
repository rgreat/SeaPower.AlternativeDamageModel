using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Noesis;

namespace AlternativeDamageModel
{
    /// <summary>
    /// The tooltip of a damaged system in a section's list: the damage level, the integrity and how fast the system is repaired
    /// (measured, as the hull's trend: the rate of its integrity over the last seconds of game time), what it is waiting for when nobody repairs it,
    /// and up to what level the game lets it be repaired (one damage level better than the worst it has had).
    /// The row is found under the mouse (the list's MouseMove), the tooltip is made for the row on the first move over it.
    /// </summary>
    static partial class DamageControlUi
    {
        sealed class SysTrack { public double T; public float V; public float Rate; }
        static readonly ConditionalWeakTable<object, SysTrack> SysTracks = new ConditionalWeakTable<object, SysTrack>();
        static readonly ConditionalWeakTable<object, object> SysHooked = new ConditionalWeakTable<object, object>();
        sealed class SysRow { public Border Holder; public object Summary; public FrameworkElement Row; }   // a system row's tooltip, the system it shows now and the row it hangs on (a list may give a row to another system)
        static readonly ConditionalWeakTable<object, SysRow> SysTips = new ConditionalWeakTable<object, SysRow>();
        static int _sysTipTick; static object _sysTipFor;
        static SysRow _sysLive; static FrameworkElement _sysLiveList;   // the row the mouse is over: its tooltip is rebuilt four times a second (SysTipTick)
        static int _tipsClear;          // 1: our tooltips are cleared, the next pass sets them again (TipRearm)
        static int _deskSeen;           // the last seen stamp of the AGI desktop switch ("rgreat.desk.switch.v1")

        static readonly ConditionalWeakTable<object, object> SysHosts = new ConditionalWeakTable<object, object>();   // a list -> the panel that holds its rows

        static PropertyInfo _pSumIsSystem, _pSumRepairing; static FieldInfo _fSumSystem, _fSumComp, _fSysMax, _fSysAlways, _fScList;
        static PropertyInfo _pSysCur, _pSysPct, _pSysType, _pSysBiggest, _pSysRepairable, _pSysName, _pSysInop; static bool _sysInit;

        static void SysInit(object summary, object system)
        {
            _sysInit = true;
            try
            {
                var ts = summary.GetType(); var tb = system.GetType();
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _pSumIsSystem = ts.GetProperty("IsSystem", all); _pSumRepairing = ts.GetProperty("IsRepairing", all);
                _fSumSystem = ts.GetField("system", all); _fSumComp = ts.GetField("compartment", all);
                _fSysMax = ReserveHits.Field(tb, "_maxIntegrity"); _fSysAlways = ReserveHits.Field(tb, "_alwaysRepairable");
                _pSysCur = Prop(tb, "CurrentIntegrity"); _pSysPct = Prop(tb, "CurrentIntegrityPercent"); _pSysType = Prop(tb, "CurrentDamageType");
                _pSysBiggest = Prop(tb, "BiggestDamageType"); _pSysRepairable = Prop(tb, "Repairable"); _pSysName = Prop(tb, "DisplayName"); _pSysInop = Prop(tb, "Inoperable");
            }
            catch (Exception e) { Trace("SysInit: " + e.Message); }
        }

        static PropertyInfo Prop(Type t, string n)
        {
            for (; t != null; t = t.BaseType) { var p = t.GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); if (p != null) return p; }
            return null;
        }

        /// <summary>Samples the integrity of the damaged systems of every section (Update): the repair rate, points a second of game time.</summary>
        static void TrackSystems(object comp, double t)
        {
            try
            {
                var sys = _compSys.GetValue(comp) as Array;
                if (sys == null) return;
                for (int i = 0; i < sys.Length; i++)
                {
                    var sc = sys.GetValue(i);
                    if (sc == null) continue;
                    if (_fScList == null) _fScList = ReserveHits.Field(sc.GetType(), "_listOfSystems");
                    var list = _fScList == null ? null : _fScList.GetValue(sc) as IList;
                    if (list == null) continue;
                    foreach (var s in list)
                    {
                        if (s == null) continue;
                        if (!_sysInit) { SysInitFromSystem(s); if (_pSysCur == null) return; }
                        float cur = F(_pSysCur.GetValue(s, null)), max = _fSysMax == null ? 0f : F(_fSysMax.GetValue(s));
                        SysTrack tr;
                        bool has = SysTracks.TryGetValue(s, out tr);
                        if (!has && cur >= max - 0.001f) continue;                   // untouched: nothing to follow
                        if (!has) { tr = new SysTrack { T = t, V = cur }; SysTracks.Add(s, tr); continue; }
                        if (t > tr.T)
                        {
                            float dt = (float)(t - tr.T);
                            if (dt > 20f || cur < tr.V - 0.0005f) tr.Rate = 0f;      // a gap, or a hit: no rate from it
                            else { float a = 1f - (float)Math.Exp(-dt / (TrendSmooth * 3f)); tr.Rate += ((cur - tr.V) / dt - tr.Rate) * a; }
                            tr.T = t; tr.V = cur;
                        }
                    }
                }
            }
            catch (Exception e) { Trace("TrackSystems: " + e.Message); }
        }

        static void SysInitFromSystem(object system)
        {
            _sysInit = true;
            var tb = system.GetType();
            _fSysMax = ReserveHits.Field(tb, "_maxIntegrity"); _fSysAlways = ReserveHits.Field(tb, "_alwaysRepairable");
            _pSysCur = Prop(tb, "CurrentIntegrity"); _pSysPct = Prop(tb, "CurrentIntegrityPercent"); _pSysType = Prop(tb, "CurrentDamageType");
            _pSysBiggest = Prop(tb, "BiggestDamageType"); _pSysRepairable = Prop(tb, "Repairable"); _pSysName = Prop(tb, "DisplayName"); _pSysInop = Prop(tb, "Inoperable");
        }

        /// <summary>Listens to the mouse over a section's list: the system row under it gets the tooltip. The tooltips are put
        /// on the rows in advance (SysTipsPass, once a tick) - Noesis opens a tooltip that was set while the mouse was already
        /// over the element only after the mouse leaves it and comes back, so setting one at the first move over the row made
        /// the first hover show nothing. While the mouse is over a row (SysTipTick) its tooltip is rebuilt four times a second:
        /// Noesis does not raise ToolTipOpening for these rows, so the old way (OpenTips) never refreshed them and the numbers
        /// moved only when the mouse did.</summary>
        static void HookSystemTips(DependencyObject list)
        {
            var fe = list as FrameworkElement;
            if (fe == null) return;
            object o;
            if (SysHooked.TryGetValue(fe, out o)) return;
            SysHooked.Add(fe, fe);
            fe.MouseMove += (s, e) =>
            {
                try
                {
                    var prev = _sysLive;   // the row the mouse is leaving (if any): its tooltip is attached here - the mouse is no longer over it
                    var hit = VisualTreeHelper.HitTest(fe, e.GetPosition(fe));
                    var src = hit.VisualHit as DependencyObject;
                    FrameworkElement row = null; object summary = null;
                    for (var p = src; p != null && !Same(p, fe); p = Parent(p))
                    {
                        var f = p as FrameworkElement; if (f == null) continue;
                        object dc = null; try { dc = f.DataContext; } catch { }
                        if (dc == null || dc.GetType().Name != "DamageSummary") continue;
                        if (summary != null && !ReferenceEquals(dc, summary)) break;
                        summary = dc; row = f;
                    }
                    _sysLiveList = fe;
                    if (row == null || summary == null) { _sysLive = null; _sysTipFor = null; AttachJustLeft(prev); return; }
                    if (_pSumIsSystem == null) { var sy0 = summary.GetType().GetField("system", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic); var sv = sy0 == null ? null : sy0.GetValue(summary); if (sv != null) SysInit(summary, sv); }
                    if (_pSumIsSystem == null || !(bool)_pSumIsSystem.GetValue(summary, null)) { _sysLive = null; _sysTipFor = null; AttachJustLeft(prev); return; }
                    var sr = EnsureSysTip(row, summary, false);   // never attached mid-hover: Noesis would not open it (see AttachJustLeft)
                    sr.Summary = summary;
                    _sysLive = sr;
                    AttachJustLeft(prev);   // a no-op while the mouse stays on this row
                    int now = Environment.TickCount;
                    if (!ReferenceEquals(_sysTipFor, row) || unchecked(now - _sysTipTick) > 500)
                    {
                        _sysTipFor = row; _sysTipTick = now;
                        sr.Holder.Child = SystemTip(summary);
                    }
                }
                catch (Exception ex) { Trace("system tip: " + ex.Message); }
            };
            fe.MouseLeave += (s, e) =>
            {
                var left = ReferenceEquals(_sysLiveList, fe) ? _sysLive : null;
                if (left != null) { _sysLive = null; _sysLiveList = null; _sysTipFor = null; }
                AttachJustLeft(left);   // the mouse is off the row: its tooltip may be set now, it opens on the next hover
            };
        }

        /// <summary>The tooltip of a system row, keyed by its container. Made at the first sight of the row - by the mouse or by
        /// the pass - with something in it to show; attached only when the mouse is NOT over the row: Noesis opens a tooltip
        /// only if it was set before the mouse came, one set mid-hover stays silent until the row is left and entered again.
        /// The pass attaches everything it can; the hovered row is attached by AttachJustLeft when the mouse leaves it.</summary>
        static SysRow EnsureSysTip(FrameworkElement row, object summary, bool attach)
        {
            SysRow sr;
            if (!SysTips.TryGetValue(row, out sr))
            {
                sr = new SysRow { Holder = new Border() /* no frame of its own: the tooltip has the game's */, Row = row, Summary = summary };
                SysTips.Add(row, sr);
                try { sr.Holder.Child = SystemTip(summary); } catch { }   // something to show before the first move over the row
                _sysTipFor = null;
            }
            else sr.Summary = summary;
            if (attach) SetTip(row, sr.Holder);
            return sr;
        }

        static void SetTip(FrameworkElement el, Border holder)
        {
            try
            {
                if (!ReferenceEquals(ToolTipService.GetToolTip(el), holder))
                {
                    ToolTipService.SetToolTip(el, holder);
                    ToolTipService.SetPlacement(el, PlacementMode.Bottom);
                    ToolTipService.SetShowDuration(el, int.MaxValue);
                }
            }
            catch { }
        }

        static void ClearTip(FrameworkElement el) { try { ToolTipService.SetToolTip(el, null); } catch { } }

        /// <summary>Attaches the tooltip of a row the mouse has left (a row change, a list leave): the attachment is held back
        /// while the mouse is over the row, because a tooltip set mid-hover does not open in Noesis.</summary>
        static void AttachJustLeft(SysRow sr)
        {
            if (sr == null || ReferenceEquals(sr, _sysLive) || sr.Row == null || Parent(sr.Row) == null) return;
            SetTip(sr.Row, sr.Holder);
        }

        /// <summary>Resets our tooltips: all are cleared now, the next pass puts them back - except the row under the mouse:
        /// it is put back by AttachJustLeft when the mouse leaves it. Noesis keeps the tooltip state of a row: once it is
        /// stuck (the tooltip was open when the AGI desktop switch moved the windows under the mouse, or the row was re-made
        /// while hovered), the row shows no hint until the attached property is cleared. And a tooltip is only ever attached
        /// off-hover: one set mid-hover stays silent - that was the mixed hints of 2026-12-12 (rows crossed in the quarter of
        /// a second between the clear and the re-set were set while hovered).</summary>
        static void TipRearm(string why)
        {
            if (_tipsClear != 0) return;
            _tipsClear = 1; _sysLive = null; _sysLiveList = null; _sysTipFor = null;
            Trace("system tips: re-armed (" + why + ")");
        }

        /// <summary>Rebuilds the tooltip of the row the mouse is over, four times a second: the numbers change (integrity, the
        /// repair rate, the teams) while the mouse stands still.</summary>
        static void SysTipTick()
        {
            var sr = _sysLive;
            if (sr == null) return;
            try
            {
                if (sr.Row == null || !sr.Row.IsVisible || Parent(sr.Row) == null) { _sysLive = null; return; }
                sr.Holder.Child = SystemTip(sr.Summary);
            }
            catch { _sysLive = null; }
        }

        /// <summary>Puts the tooltips on every system row of every section list before the mouse comes over it, and on the rows
        /// the game has rebuilt meanwhile. Runs once a tick; a row that has its tooltip already is left alone (its summary is
        /// freshened: the game may give the row another system).</summary>
        static void SysTipsPass(ViewState st)
        {
            if (st == null || st.Cols == null) return;
            try
            {
                var d = System.AppDomain.CurrentDomain.GetData("rgreat.desk.switch.v1");
                if (d is int && (int)d != _deskSeen) { _deskSeen = (int)d; TipRearm("AGI desktop switch"); }   // AGI moved the windows: the tooltip state may be stuck
            }
            catch { }
            if (_tipsClear != 0)
            {
                _tipsClear = 0;
                foreach (var kv in SysTips) { var f = kv.Value == null ? null : kv.Value.Row; if (f != null) ClearTip(f); }
                return;   // the next pass (a quarter of a second later) sets the tooltips again
            }
            var live = _sysLive;
            foreach (var c in st.Cols)
            {
                var list = c.List as FrameworkElement;
                if (list == null) continue;
                var host = SysItemsHost(list);   // the panel that holds the rows
                if (host == null) continue;
                int n = 0;
                try { n = VisualTreeHelper.GetChildrenCount(host); } catch { }
                for (int k = 0; k < n; k++)
                {
                    var item = VisualTreeHelper.GetChild(host, k) as FrameworkElement;
                    if (item == null) continue;
                    if (Parent(item) == null) continue;   // a detached row: the list has rebuilt and this one is already out
                    object dc = null; try { dc = item.DataContext; } catch { }
                    if (dc == null || dc.GetType().Name != "DamageSummary") continue;
                    if (_pSumIsSystem == null)
                    {
                        var sy0 = dc.GetType().GetField("system", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var sv = sy0 == null ? null : sy0.GetValue(dc);
                        if (sv == null) continue;
                        SysInit(dc, sv);
                        if (_pSumIsSystem == null) return;
                    }
                    bool isSys = false; try { isSys = (bool)_pSumIsSystem.GetValue(dc, null); } catch { }
                    if (!isSys) continue;   // the fire and flooding rows have no tooltip of ours
                    bool hovered = live != null && ReferenceEquals(live.Row, item);
                    EnsureSysTip(item, dc, !hovered);   // the hovered row is attached when the mouse leaves it (AttachJustLeft)
                }
            }
        }

        /// <summary>The panel that holds a list's rows: the parent of the first row found (a descendant whose data context is a
        /// summary and whose parent's is not). Found once per list; while it is not found the looking is repeated - it costs a
        /// small walk of the list's own template, nothing else.</summary>
        static DependencyObject SysItemsHost(FrameworkElement list)
        {
            object o;
            if (SysHosts.TryGetValue(list, out o))
            {
                var host = o as DependencyObject;
                if (InsideOf(host, list)) return host;   // the cached panel may be dead: a re-made list (a re-opened window) makes a new one
                SysHosts.Remove(list);
                Trace("system tips: the items host of a list is stale, looked again");
            }
            DependencyObject found = null;
            var stack = new System.Collections.Generic.Stack<DependencyObject>();
            stack.Push(list);
            int seen = 0;
            while (stack.Count > 0 && seen < 100 && found == null)
            {
                var e = stack.Pop(); seen++;
                int n = 0; try { n = VisualTreeHelper.GetChildrenCount(e); } catch { }
                for (int k = 0; k < n && found == null; k++)
                {
                    var f = VisualTreeHelper.GetChild(e, k) as FrameworkElement;
                    if (f == null) continue;
                    object dc = null; try { dc = f.DataContext; } catch { }
                    if (dc == null || dc.GetType().Name != "DamageSummary") { stack.Push(f); continue; }
                    var up = Parent(f) as FrameworkElement;
                    object dcUp = null; try { dcUp = up == null ? null : up.DataContext; } catch { }
                    if (dcUp != null && dcUp.GetType().Name == "DamageSummary") continue;   // inside a row still: keep walking under it
                    found = e;   // e holds the first row: that is the items panel
                }
            }
            if (found != null) SysHosts.Add(list, found);
            return found;
        }

        /// <summary>Whether the element is the root itself or hangs below it in the visual tree (up to 20 levels).</summary>
        static bool InsideOf(DependencyObject e, DependencyObject root)
        {
            if (e == null || root == null) return false;
            int n = 0;
            for (var p = e; p != null && n < 20; p = Parent(p), n++) if (Same(p, root)) return true;
            return false;
        }

        static readonly ConditionalWeakTable<object, object> HaloDone = new ConditionalWeakTable<object, object>();

        /// <summary>
        /// The names of destroyed systems are drawn black by the game and are lost on the dark panel. A style in the list's resources gives them a light red-white glow
        /// (a shadow without an offset): a trigger on the row's data (a system with the damage level 4, Destroyed), so the glow comes and goes by itself when the game
        /// makes or changes a row; nothing is scanned or polled. Put once per list.
        /// </summary>
        static void HaloStyle(DependencyObject list)
        {
            var fe = list as FrameworkElement;
            if (fe == null) return;
            object o; if (HaloDone.TryGetValue(fe, out o)) return;
            HaloDone.Add(fe, fe);
            var style = new Style(); style.TargetType = typeof(TextBlock);
            try { var basic = FindStyle(fe, typeof(TextBlock)); if (basic != null) style.BasedOn = basic; } catch { }
            var trigger = new MultiDataTrigger();
            var c1 = new Condition(); c1.Binding = new Binding("IsSystem"); c1.Value = true;
            var c2 = new Condition(); c2.Binding = new Binding("DamageIntensity"); c2.Value = 4;
            trigger.Conditions.Add(c1); trigger.Conditions.Add(c2);
            var set = new Setter(); set.Property = UIElement.EffectProperty; set.Value = new DropShadowEffect { Color = Color.FromRgb(255, 170, 150), BlurRadius = 7f, ShadowDepth = 0f, Opacity = 1f };
            trigger.Setters.Add(set);
            style.Triggers.Add(trigger);
            fe.Resources[typeof(TextBlock)] = style;
            Trace("Halo: a style for destroyed systems put on a list of " + fe.GetType().Name);

            // [UI] ShowAllSystems: the game's row style collapses a row with the damage level 0 (a system that is not damaged); this one, based on it, shows a system row again
            // while the flag is on (a binding to the flag, so the option works at once)
            try
            {
                var rowBase = FindStyle(fe, typeof(ListBoxItem));
                if (rowBase != null)
                {
                    var rs = new Style(); rs.TargetType = typeof(ListBoxItem); rs.BasedOn = rowBase;
                    var mt = new MultiDataTrigger();
                    var k1 = new Condition(); k1.Binding = new Binding("IsSystem"); k1.Value = true;
                    var k2 = new Condition(); k2.Binding = new Binding("DamageIntensity"); k2.Value = 0;
                    var kb = new Binding("ShowAll"); kb.Source = ShowAllFlag.Instance;
                    var k3 = new Condition(); k3.Binding = kb; k3.Value = true;
                    mt.Conditions.Add(k1); mt.Conditions.Add(k2); mt.Conditions.Add(k3);
                    var vis = new Setter(); vis.Property = UIElement.VisibilityProperty; vis.Value = Visibility.Visible;
                    mt.Setters.Add(vis);
                    rs.Triggers.Add(mt);
                    fe.Resources[typeof(ListBoxItem)] = rs;
                    var ics = fe as ItemsControl; if (ics != null) ics.ItemContainerStyle = rs;   // also direct: rows made before this are restyled
                    Trace("Show all systems: a row style put on a list");
                }
                else Trace("Show all systems: the game's row style was not found; " + ResourceChain(fe));
            }
            catch (Exception ex) { Trace("Show all systems: " + ex.Message); }
        }

        /// <summary>The style of a type (the game's implicit one) from the resources of the element or of the nearest parent that has it.</summary>
        static Style FindStyle(FrameworkElement fe, Type type)
        {
            try { var s0 = fe.TryFindResource(type) as Style; if (s0 != null) return s0; } catch { }
            int n = 0;
            for (var q = fe as DependencyObject; q != null && n < 60; q = Parent(q), n++)
            {
                var f = q as FrameworkElement; if (f == null) continue;
                try
                {
                    var rd = f.Resources; if (rd == null) continue;
                    if (rd.Contains(type)) { var s = rd[type] as Style; if (s != null) return s; }
                    // the game's implicit styles are not found by the type as a key: look at the styles themselves
                    foreach (var key in rd.Keys)
                    {
                        var st = rd[key] as Style;
                        if (st != null && st.TargetType == type) return st;
                    }
                }
                catch { }
            }
            try { return InDictionary(GUI.GetApplicationResources(), type, 0); } catch { return null; }
        }

        /// <summary>A style of the type in a dictionary or in the ones merged into it (the theme).</summary>
        static Style InDictionary(ResourceDictionary rd, Type type, int depth)
        {
            if (rd == null || depth > 8) return null;
            foreach (var key in rd.Keys) { var st = rd[key] as Style; if (st != null && st.TargetType == type) return st; }
            foreach (var m in rd.MergedDictionaries) { var r = InDictionary(m, type, depth + 1); if (r != null) return r; }
            return null;
        }

        /// <summary>Diagnostics: what each parent of the list has in its resources (count, and whether it holds a style of the row type).</summary>
        static string ResourceChain(FrameworkElement fe)
        {
            var sb = new StringBuilder("parents:");
            int n = 0;
            for (var q = fe as DependencyObject; q != null && n < 25; q = Parent(q), n++)
            {
                var f = q as FrameworkElement; if (f == null) continue;
                string info = "?";
                try { var rd = f.Resources; info = rd == null ? "none" : rd.Count.ToString();
                    if (rd != null && rd.Count > 0 && rd.Count < 10) { var ks = new StringBuilder(); foreach (var key in rd.Keys) { var st = rd[key] as Style; ks.Append(' ').Append(key == null ? "null" : key.GetType().Name + ":" + key).Append(st != null && st.TargetType != null ? "->" + st.TargetType.Name : ""); } info += ks; } } catch { }
                sb.Append(' ').Append(f.GetType().Name).Append('(').Append(info).Append(')');
            }
            return sb.ToString();
        }

        /// <summary>The [UI] ShowAllSystems switch the rows' style is bound to: changing it shows or hides the undamaged systems at once.</summary>
        public sealed class ShowAllFlag : System.ComponentModel.INotifyPropertyChanged
        {
            public static readonly ShowAllFlag Instance = new ShowAllFlag();
            bool _on;
            public bool ShowAll
            {
                get { return _on; }
                set { if (_on == value) return; _on = value; var h = PropertyChanged; if (h != null) h(this, new System.ComponentModel.PropertyChangedEventArgs("ShowAll")); }
            }
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        }

        static string Level(object type)
        {
            switch (type == null ? "" : type.ToString())
            {
                case "No": return Loc.T("none");
                case "Light": return Loc.T("light");
                case "Medium": return Loc.T("medium");
                case "Severe": return Loc.T("severe");
                case "Destroyed": return Loc.T("destroyed");
                default: return type == null ? "?" : type.ToString().ToLowerInvariant();
            }
        }

        // the damage levels by the integrity (BaseSystem.SetCurrentDamageType): over 90% none, over 60 light, over 20 medium, over 1 severe
        static float LevelTop(string biggest)
        {
            switch (biggest) { case "Light": return 90f; case "Medium": return 60f; case "Severe": return 20f; default: return -1f; }
        }

        static string Clock2(float seconds)
        {
            int s = (int)Math.Max(0f, seconds + 0.5f);
            return (s / 60).ToString("0", CultureInfo.InvariantCulture) + ":" + (s % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        static FrameworkElement SystemTip(object summary)
        {
            var root = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(10f) };
            Func<string, Color, bool, TextBlock> line = (t, c, bold) => new TextBlock { Text = t, FontSize = 12f, Foreground = new SolidColorBrush(c), FontWeight = bold ? FontWeight.Bold : FontWeight.Normal, Margin = new Thickness(0f, 1f, 0f, 1f) };
            var text = Color.FromRgb(225, 228, 232); var dim = Color.FromRgb(150, 156, 164);
            try
            {
                var sysObj = _fSumSystem == null ? null : _fSumSystem.GetValue(summary);
                if (sysObj == null) { root.Children.Add(line(Loc.T("System"), text, true)); return root; }
                float cur = F(_pSysCur.GetValue(sysObj, null)), max = F(_fSysMax.GetValue(sysObj)), pct = F(_pSysPct.GetValue(sysObj, null));
                string type = _pSysType.GetValue(sysObj, null).ToString(), biggest = _pSysBiggest.GetValue(sysObj, null).ToString();
                bool repairable = _pSysRepairable == null || (bool)_pSysRepairable.GetValue(sysObj, null);
                bool always = _fSysAlways != null && (bool)_fSysAlways.GetValue(sysObj);
                string name = null;
                try { var dn = _pSysName == null ? null : _pSysName.GetValue(sysObj, null); if (dn != null) { var pv = dn.GetType().GetProperty("Value"); name = pv == null ? dn as string : pv.GetValue(dn, null) as string; } } catch { }
                bool inop = false;
                try { var io = _pSysInop == null ? null : _pSysInop.GetValue(sysObj, null); if (io != null) inop = (bool)io.GetType().GetProperty("Value").GetValue(io, null); } catch { }
                bool repairing = _pSumRepairing != null && (bool)_pSumRepairing.GetValue(summary, null);
                // the repair as the mod knows it (not the game's flag, which goes off whenever the integrity did not grow over its last 10 frames):
                // a team of the section works on systems and this is the system RepairSystems takes; the rate from the game's formula
                // (teams x Crew._systemRepair x SystemRepairSpeed x DCTeamEffectiveness x their health / fatigue x the fire penalty)
                // a system may stand in the lists of several sections (an engine, a long magazine): each section whose teams work on systems and
                // take it first repairs it - the rate is the sum, the teams are counted over those sections
                float rate = 0f; int wSys = 0; float effSys = 1f; bool known = false, elsewhere = false;
                {
                    object rc0; int ri0;
                    if (SysRepairFix.Ready && SysSection(summary, out rc0, out ri0))
                    {
                        known = true;
                        var arr0 = _compSys.GetValue(rc0) as Array;
                        float effSum = 0f;
                        for (int j = 0; arr0 != null && j < arr0.Length; j++)
                        {
                            var scj = arr0.GetValue(j);
                            if (scj == null) continue;
                            if (j != ri0)
                            {
                                if (_fScList == null) _fScList = ReserveHits.Field(scj.GetType(), "_listOfSystems");
                                var lj = _fScList == null ? null : _fScList.GetValue(scj) as IList;
                                if (lj == null || !lj.Contains(sysObj)) continue;
                            }
                            int wj; float ej; int bj; SysTeams(rc0, j, out wj, out ej, out bj);
                            if (wj <= 0 || !ReferenceEquals(SysRepairFix.Target(scj), sysObj)) continue;
                            float fireMul = DcTeams.FireWorkEff < 1f && DcControl.FireIn(rc0, j) ? DcTeams.FireWorkEff : 1f;
                            rate += wj * DcControl.SysRepairBase(rc0) * (DcTeams.IsEnabled() ? DcTeams.Effectiveness * ej * fireMul : 1f);
                            wSys += wj; effSum += ej * wj;
                            if (j != ri0) elsewhere = true;
                        }
                        repairing = wSys > 0;
                        if (wSys > 0) effSys = effSum / wSys;
                    }
                }

                root.Children.Add(line(string.IsNullOrEmpty(name) ? Loc.T("System") : name, text, true));
                root.Children.Add(line(Loc.F("Damage: {0}, integrity {1} / {2} ({3})", Level(type), cur.ToString("0.#", CultureInfo.InvariantCulture), max.ToString("0.#", CultureInfo.InvariantCulture), Pc(pct)) + (inop ? ", " + Loc.T("out of order") : ""), text, false));

                // how it stands with the repair: the rate is the measured one (points of integrity a second of game time)
                if (!known) { SysTrack tr; SysTracks.TryGetValue(sysObj, out tr); rate = tr == null ? 0f : tr.Rate; }   // members not found: the measured rate
                float top = LevelTop(biggest);
                bool limitReached = biggest != type && Rank(type) < Rank(biggest);    // already one level better than the worst it has had: no more repair
                if (type == "Destroyed" && !always) root.Children.Add(line(Loc.T("Destroyed: cannot be repaired"), dim, false));
                else if (!repairable) root.Children.Add(line(Loc.T("Cannot be repaired"), dim, false));
                else if (limitReached) root.Children.Add(line(Loc.T("Repaired as far as it can be"), dim, false));
                else
                {
                    if (repairing && rate > 0.0001f && max > 0f)
                    {
                        root.Children.Add(line(Loc.F("Being repaired: +{0} per minute (+{1} of its integrity)", (rate * 60f).ToString("0.0", CultureInfo.InvariantCulture), Pc(100f * rate * 60f / max)), text, false));
                        if (top > 0f && pct < top) root.Children.Add(line(Loc.F("Level {0} in {1}", Level(NextBetter(type)), Clock2((top + 0.01f - pct) * max / 100f / rate)), text, false));
                    }
                    else if (repairing) root.Children.Add(line(Loc.T("Being repaired"), text, false));
                    if (repairing && wSys > 0)
                        root.Children.Add(line(Loc.F(elsewhere ? "Teams repairing it (from other sections too): {0}, efficiency {1}%" : "Teams repairing systems here: {0}, efficiency {1}%",
                                                     wSys.ToString(CultureInfo.InvariantCulture), Math.Round(effSys * 100f).ToString("0", CultureInfo.InvariantCulture)), dim, false));
                    else
                    {
                        string why = Loc.T("Waiting for a team");
                        try
                        {
                            var sc = _fSumComp == null ? null : _fSumComp.GetValue(summary);
                            var comp = _colsComp.Target; var arr = _compSys.GetValue(comp) as Array;
                            int i = arr == null ? -1 : Array.IndexOf(arr, sc);
                            var counts = _compTeams.GetValue(comp, null) as int[];
                            if (i >= 0 && counts != null && counts[i] <= 0) why = Loc.T("No damage control team in the section");
                            else if (i >= 0 && SectionEffects.Locked(comp, i)) why = Loc.T("The section is flooded: no repair");
                            else if (i >= 0)
                            {
                                int w; float e; int busy; SysTeams(comp, i, out w, out e, out busy);
                                if (w > 0) why = Loc.T("The team here repairs another system of the section first");
                                else if (busy != TaskNone) why = Loc.F("The team here is busy: {0}", TaskName(busy));
                            }
                        }
                        catch { }
                        root.Children.Add(line(why, dim, false));
                    }
                    if (top > 0f) root.Children.Add(line(Loc.F("The game lets it be repaired up to {0} (one level better than the worst it had)", Pc(top)), dim, false));
                }
            }
            catch (Exception e) { Trace("SystemTip: " + e.Message); root.Children.Add(line(Loc.T("System"), text, true)); }
            return root;
        }

        /// <summary>The section of a system's summary (and the ship): false when unknown.</summary>
        static bool SysSection(object summary, out object comp, out int i)
        {
            comp = null; i = -1;
            try
            {
                var sc = _fSumComp == null ? null : _fSumComp.GetValue(summary);
                comp = _colsComp.Target; var arr = comp == null ? null : _compSys.GetValue(comp) as Array;
                i = arr == null ? -1 : Array.IndexOf(arr, sc);
                return i >= 0;
            }
            catch { return false; }
        }

        /// <summary>The teams of section i that repair systems now: their number and mean efficiency (health, fatigue; the engine penalty does not apply to systems);
        /// busy = what the first other team does (TaskNone when none works at anything else).</summary>
        static void SysTeams(object comp, int i, out int working, out float eff, out int busy)
        {
            working = 0; eff = 1f; busy = TaskNone;
            try
            {
                var counts = _compTeams.GetValue(comp, null) as int[];
                int n = counts != null && i < counts.Length ? counts[i] : 0;
                if (n <= 0) return;
                int[] forced, actual;
                DcControl.GetTeams(comp, i, n, out forced, out actual);
                var here = DcTeams.InSection(comp, i);
                float sum = 0f;
                for (int k = 0; k < n && k < actual.Length; k++)
                {
                    int did = actual[k];
                    if (did == TaskSystems) { working++; sum += k < here.Count ? DcTeams.EffOf(here[k].Health, here[k].Fatigue) : 1f; }
                    else if (busy == TaskNone && did != TaskNone && did != TaskIdle) busy = did;
                }
                if (working > 0) eff = sum / working;
            }
            catch { }
        }

        static int Rank(string type)
        {
            switch (type) { case "No": return 0; case "Light": return 1; case "Medium": return 2; case "Severe": return 3; case "Destroyed": return 4; default: return 0; }
        }

        static string NextBetter(string type)
        {
            switch (type) { case "Destroyed": return "Severe"; case "Severe": return "Medium"; case "Medium": return "Light"; default: return "No"; }
        }
    }
}
