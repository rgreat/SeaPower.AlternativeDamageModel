using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Noesis;

namespace AlternativeDamageModel
{
    /// <summary>
    /// The map icons' canvases ("UnitIcon", for ContactIntel), taken where the game itself makes them, with no walk of any window:
    /// every map unit is a SeapowerUI.GizmoHost (UnitOverlay.xaml, the template of MapUnitViewModel). Its UpdateHost (from the host's own
    /// Loaded handler and its Layer change, game code) gives the content (Gizmo) a NameScope of its names and the DataContext of the host:
    /// a postfix there takes the canvas by its name (one lookup per icon, when the game makes or moves it). Its Cleanup (the host's Unloaded)
    /// lets it go. The game's own handlers run where a mod's class handlers for Loaded do not (the game beta 261130).
    /// The weapon texts of the bottom panel are not here: Rgreat.Hub.StatusPanel (shared with Weapons Control) paints them.
    /// </summary>
    static class UiScan
    {
        public static Action<string> Trace = s => { };
        public static readonly List<Canvas> Icons = new List<Canvas>();      // the map icons' canvases ("UnitIcon")
        public static bool Failed;       // the game's GizmoHost could not be hooked: ContactIntel writes to the icons' info lines instead
        static bool _started;
        static PropertyInfo _gizmo;
        static readonly ConditionalWeakTable<object, Canvas> IconByContext = new ConditionalWeakTable<object, Canvas>();
        static int _logs;

        /// <summary>The canvas of the map icon whose view model this is (null: not made yet).</summary>
        public static Canvas IconOf(object viewModel)
        {
            Canvas cv;
            return viewModel != null && IconByContext.TryGetValue(viewModel, out cv) ? cv : null;
        }

        public static bool Started { get { return _started; } }

        /// <summary>Once, with the patches: hooks GizmoHost.UpdateHost (an icon made or moved) and GizmoHost.Cleanup (an icon gone).</summary>
        public static bool Init(Harmony harmony, Assembly asm)
        {
            if (_started) return !Failed;
            _started = true;
            try
            {
                var host = asm.GetType("SeapowerUI.GizmoHost");
                var update = host == null ? null : AccessTools.Method(host, "UpdateHost");
                var cleanup = host == null ? null : AccessTools.Method(host, "Cleanup");
                _gizmo = host == null ? null : host.GetProperty("Gizmo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (update == null || cleanup == null || _gizmo == null) { Failed = true; Trace("UiScan: GizmoHost.UpdateHost / Cleanup / Gizmo not found: no notes under the map icons"); return false; }
                var me = typeof(UiScan);
                harmony.Patch(update, postfix: new HarmonyMethod(me.GetMethod("UpdateHostPostfix", BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(cleanup, prefix: new HarmonyMethod(me.GetMethod("CleanupPrefix", BindingFlags.Static | BindingFlags.NonPublic)));
                return true;
            }
            catch (Exception e) { Failed = true; Trace("UiScan.Init: " + e.Message); return false; }
        }

        /// <summary>The canvas named UnitIcon of a unit's own host: looked up in the NameScope that UpdateHost gave the host's content (that scope
        /// only: FindName would climb to the scope above and give a host inside the icon - ContactIntel's note is one - the unit's canvas).
        /// Null for any other gizmo: the formation's host, the other layers' items (MapLayerItems' UnitIcon is a StackPanel), the notes.</summary>
        static Canvas CanvasOf(object host)
        {
            var fe = _gizmo.GetValue(host, null) as FrameworkElement;
            if (fe == null) return null;
            NameScope ns = null;
            try { ns = NameScope.GetNameScope(fe); } catch { }
            if (ns == null) return null;
            object o = null;
            try { o = ns.FindName("UnitIcon"); } catch { }
            var cv = o as Canvas;
            if (cv == null || ReferenceEquals(cv, fe)) return null;
            for (DependencyObject p = cv; p != null; p = VisualTreeHelper.GetParent(p)) if (ReferenceEquals(p, fe)) return cv;   // inside this content only
            return null;
        }

        static bool _busy;   // ContactIntel.IconLoaded adds the note, itself a GizmoHost: its UpdateHost comes back here

        static void UpdateHostPostfix(object __instance)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                var cv = CanvasOf(__instance);
                if (cv == null) return;
                AddIcon(cv);
                if (_logs < 1) { _logs++; Trace("UiScan: the first map icon taken from GizmoHost.UpdateHost"); }
            }
            catch (Exception e) { Trace("UiScan.UpdateHost: " + e.Message); }
            finally { _busy = false; }
        }

        static void CleanupPrefix(object __instance)
        {
            try
            {
                var cv = CanvasOf(__instance);
                if (cv == null || !Icons.Remove(cv)) return;
                Pending.Remove(cv);
                cv.DataContextChanged -= OnContextChanged;
                var dc = cv.DataContext;
                Canvas mapped;
                if (dc != null && IconByContext.TryGetValue(dc, out mapped) && ReferenceEquals(mapped, cv)) IconByContext.Remove(dc);
            }
            catch (Exception e) { Trace("UiScan.Cleanup: " + e.Message); }
        }

        static void AddIcon(Canvas cv)
        {
            if (!Icons.Contains(cv))
            {
                Icons.Add(cv);
                cv.DataContextChanged -= OnContextChanged;
                cv.DataContextChanged += OnContextChanged;
            }
            Map(cv);   // again on every UpdateHost: it sets the content's DataContext
            if (!Pending.Contains(cv)) Pending.Add(cv);   // the note is added in the mod's Update (Flush), not inside the game's UpdateHost
        }

        static readonly List<Canvas> Pending = new List<Canvas>();

        /// <summary>Every frame (ADM Update): the icons taken since the last frame get their notes.</summary>
        public static void Flush()
        {
            if (Pending.Count == 0) return;
            var list = Pending.ToArray();
            Pending.Clear();
            foreach (var cv in list)
            {
                try { if (Icons.Contains(cv)) ContactIntel.IconLoaded(cv); }
                catch (Exception e) { Trace("UiScan.Flush: " + e.Message); }
            }
        }

        static void OnContextChanged(object sender, DependencyPropertyChangedEventArgs a)
        {
            try
            {
                var cv = sender as Canvas;
                if (cv == null) return;
                var old = a.OldValue;
                Canvas mapped;
                if (old != null && IconByContext.TryGetValue(old, out mapped) && ReferenceEquals(mapped, cv)) IconByContext.Remove(old);
                Map(cv);
                if (!Pending.Contains(cv)) Pending.Add(cv);
            }
            catch (Exception ex) { Trace("UiScan.ContextChanged: " + ex.Message); }
        }

        static void Map(Canvas cv)
        {
            var dc = cv.DataContext;
            if (dc == null) return;
            Canvas mapped;
            if (IconByContext.TryGetValue(dc, out mapped))
            {
                if (ReferenceEquals(mapped, cv)) return;
                IconByContext.Remove(dc);
            }
            IconByContext.Add(dc, cv);
        }
    }
}
