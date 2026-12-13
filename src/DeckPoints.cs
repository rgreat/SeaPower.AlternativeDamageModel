// ======================================================================================================================
// Shared rgreat deck-point core (the SeaPower.AlternativeBase repository): the exact deck points of a ship's hull,
// computed once per ship from its own coll_hull* collider meshes. The canonical copy is src/DeckPoints.cs of
// https://github.com/rgreat/SeaPower.AlternativeBase ; change it there and copy it to the mods with tools/sync.sh, unchanged.
// It has no game logic of its own and no settings: mods install it (Init with the game assembly), ask it for points
// (PointsOf) and decide themselves what the points are for.
//
// What it computes (all numbers in the ship's Compartments._compartmentsTransform local space, the frame the game's own
// buoyancy sampling uses): one port / starboard pair per damage-model section (Sections = 5 - the game's damage model
// always has exactly 5 sections - so 10 points), each at that section's own centre z, at the deck corner of that side.
// "Deck height" means the top of the ship's HULL-ONLY geometry (the coll_hull* pieces the game itself keys in
// ObjectBaseParameters._meshCollidersNames): turrets, masts, radars, funnels, the bridge and every other sub-model are
// deliberately excluded, since they say nothing about where the hull itself sits relative to the water. If a ship has no
// coll_hull* collider, or a hull mesh cannot be read (Read/Write off: an unreadable mesh is read back from the GPU
// buffers; if that fails too), or a deck corner is not found, the ship gets ShipPoints.Exact = false - no points, the
// caller keeps its own rules. There is no approximate fallback: the points are exact (mesh triangles) or absent.
//
// The corner (two passes, DeckCornerAtMesh): first the true outboard edge at this z, from every triangle edge crossing
// the z plane (exact, by linear interpolation); then, among only the points within a thin strip of that edge, the
// highest. [General] DeckPointMethod (Method, 1 = the default) picks the algorithm: Envelope (DeckCornerEnvelope) also
// follows the outer wall upward from that corner while the envelope goes on without a jump - it may lean in (a
// tumblehome), a step inward at the deck edge or a raised forecastle further inboard ends it - so a hull whose sides
// lean in above the waterline gets the corner at the deck, not at its widest point; Classic is the plain two-pass
// corner, kept for comparison. The points are moved InwardShift (a share of their distance from the centreline) closer
// to it, so a point sits on the deck, not exactly on the gunwale.
//
// A hull collider is accepted only when its length agrees with the ship (ColliderLengthOk: within 15% of the ini Length,
// else within 15% .. 130% of the visible hull model's own length - the ini Length is often not the model's, Komar 38.6 m
// for a 25 m boat); a broken or partial collider mesh in a mod means no points, not wrong ones.
//
// Users: Alternative Damage Model (flooding over the deck edge, the debug visualisation ShowDeckCorners /
// ShowHullCollider / HideShipModel in its DeckCorners.cs wrapper) and Alternative Special Effects (fire / smoke points
// placed on the deck; ships without exact deck points keep the game's own ini fire points).
// Wave helpers: SeaLevel (the flat sea level, Ocean.Instance.level) and QueryWave (Ocean.Instance.QueryWaves), Ocean
// found by scanning the loaded assemblies (it is not in any referenced DLL), reached by reflection.
// ======================================================================================================================
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Rgreat.Hub
{
    /// <summary>The shared deck-point core; see the file header. One copy per mod assembly - the static state is per copy.</summary>
    public static class DeckPoints
    {
        public static Action<string> Trace = s => { };
        public static Action<string> Warn = s => { };

        static bool _ok;
        static FieldInfo _fObp, _fMeshNames, _fCompTransform;
        static PropertyInfo _pCompartments, _pOceanInstance, _pSharedMesh;
        static MethodInfo _mQueryWaves;
        // UnityEngine.MeshCollider lives in UnityEngine.PhysicsModule, which isn't one of this mod's referenced DLLs
        // its one property used here (sharedMesh) is read by reflection;
        // everything else works through its Component base (already referenced via UnityEngine.CoreModule).

        /// <summary>Binds the game's types and fields (SeaPower.ObjectBase / ObjectBaseParameters / Compartments, the
        /// mesh collider map, the compartments transform) and finds the ocean. No Harmony patch here: patches belong to
        /// the mod that owns a UI. false: the game changed and the points are unavailable (PointsOf returns null).</summary>
        public static bool Init(Assembly asm)
        {
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type tObjBase = asm.GetType("SeaPower.ObjectBase");
                Type tObp = asm.GetType("SeaPower.ObjectBaseParameters");
                Type tComp = asm.GetType("SeaPower.Compartments");
                if (tObjBase == null || tObp == null || tComp == null)
                { Warn("Deck points: SeaPower types not found; the deck points are off."); return false; }
                _pCompartments = tObjBase.GetProperty("Compartments", all);
                _fObp = tObjBase.GetField("_obp", all);
                _fMeshNames = tObp.GetField("_meshCollidersNames", all);
                _fCompTransform = tComp.GetField("_compartmentsTransform", all);
                Type tMeshCollider = Type.GetType("UnityEngine.MeshCollider, UnityEngine.PhysicsModule");
                _pSharedMesh = tMeshCollider == null ? null : tMeshCollider.GetProperty("sharedMesh", all);
                if (_pCompartments == null || _fObp == null || _fMeshNames == null || _fCompTransform == null || _pSharedMesh == null)
                { Warn("Deck points: expected fields not found (game updated?); the deck points are off."); return false; }
                FindOcean();
                _ok = true;
                return true;
            }
            catch (Exception e) { Warn("Deck points init failed: " + e.Message); Trace(e.ToString()); return false; }
        }

        static void FindOcean()
        {
            try
            {
                Type tOcean = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = a.GetTypes(); } catch { continue; }
                    foreach (var t in types) if (t.Name == "Ocean") { tOcean = t; break; }
                    if (tOcean != null) break;
                }
                if (tOcean == null) { Warn("Deck corners: no 'Ocean' type found; lines will start at deck level (no wave height)."); return; }
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                _pOceanInstance = tOcean.GetProperty("Instance", all);
                _mQueryWaves = tOcean.GetMethod("QueryWaves", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new[] { typeof(float), typeof(float), typeof(bool) }, null);
                if (_pOceanInstance == null || _mQueryWaves == null)
                    Warn("Deck corners: Ocean.Instance.QueryWaves not found; lines will start at deck level (no wave height).");
            }
            catch (Exception e) { Trace("Deck corners FindOcean: " + e.Message); }
        }

        /// <summary>What is known about a ship's deck points: computed once per ship (first Select or first flooding tick) and kept.</summary>
        public sealed class ShipPoints
        {
            public bool Exact;                 // the points are usable (full mesh algorithm, collider length ok)
            public Vector3[] Points;           // local to ShipT, 10 (port/starboard per section, from the stern: z ascending); null if !Exact
            public float Width = 0.01f;
            public Transform ShipT;            // Compartments._compartmentsTransform
            public List<Component> Hull;       // the ship's coll_hull* MeshColliders (may be empty)
        }
        static System.Runtime.CompilerServices.ConditionalWeakTable<object, ShipPoints> _shipPoints = new System.Runtime.CompilerServices.ConditionalWeakTable<object, ShipPoints>();

        /// <summary>Deck points of any ship (unit = SeaPower.ObjectBase); null if the feature did not start or the ship is not ready yet
        /// (tried again next time). A ship without usable points gets an object with Exact = false (kept). A ship whose Compartments are
        /// not wired yet (during Compartments.Init) is not cached: the same call a tick later recomputes it.</summary>
        /// <summary>Ships the user took off the Deck Points (the settings window): treated like a ship with no hull collider.</summary>
        public static Func<object, bool> NoPoints = c => false;
        static readonly ShipPoints _noPoints = new ShipPoints { Hull = new List<Component>() };

        public static int Method = 1;

        /// <summary>The method changed: the cached points of every ship are dropped (the mod redraws its own view).</summary>
        public static void SetMethod(int m)
        {
            if (m == Method) return;
            Method = m;
            _shipPoints = new System.Runtime.CompilerServices.ConditionalWeakTable<object, ShipPoints>();
        }

        /// <summary>GameObjects the calling mod draws itself (ADM's translucent hull overlays): ModelLength skips their renderers,
        /// so an overlay does not count into the ship's model length.</summary>
        public static readonly HashSet<GameObject> OverlayObjects = new HashSet<GameObject>();

        static readonly HashSet<string> _warnedOnce = new HashSet<string>();   // each warning once per ship / mesh name

        public static ShipPoints PointsOf(object unit)
        {
            if (!_ok || unit == null) return null;
            try { if (NoPoints(_pCompartments.GetValue(unit, null))) return _noPoints; } catch { }
            ShipPoints sp;
            if (_shipPoints.TryGetValue(unit, out sp)) return sp;
            bool keep;
            sp = Compute(unit, out keep);
            if (sp != null && keep) _shipPoints.Add(unit, sp);
            return sp;
        }

        static ShipPoints Compute(object unit, out bool keep)
        {
            keep = false;
            try
            {
                object comp = _pCompartments.GetValue(unit, null);
                if (comp == null) return new ShipPoints();          // not a ship with compartments - or not wired yet (the game assigns
                                                                    // Vessel._compartments after the Compartments constructor runs, so during
                                                                    // Compartments.Init the property still reads null; never cached, the next
                                                                    // call recomputes)
                object obp = _fObp.GetValue(unit);
                if (obp == null) { Trace("Deck corners: '" + SafeName(unit) + "' has no ObjectBaseParameters; collider overlay and points are off."); return null; }
                var hull = HullColliders(obp);
                if (hull.Count == 0)
                {
                    string name = SafeName(unit);
                    if (_warnedOnce.Add(name)) Warn("Deck corners: '" + name + "' has no coll_hull* collider; its lines and collider overlay are off.");
                    keep = true; return new ShipPoints { Hull = hull };
                }
                Transform shipT = _fCompTransform.GetValue(comp) as Transform;
                if (shipT == null) { Trace("Deck corners: '" + SafeName(unit) + "' has no compartments transform; collider overlay and points are off."); return null; }
                var sp = new ShipPoints { ShipT = shipT, Hull = hull };
                try
                {
                    int n = 0;
                    foreach (var mc in hull)
                    {
                        Mesh ms = SharedMesh(mc);
                        var bb = PieceBoxes(shipT, new List<Component> { mc })[0];
                        Trace("Deck corners hull piece " + (++n) + "/" + hull.Count + " '" + mc.gameObject.name + "' mesh '" + ms.name + "' verts " + ms.vertexCount + (ms.isReadable ? "" : " (unreadable)") + " active " + mc.gameObject.activeInHierarchy + ", ship-local z " + bb.Min.z.ToString("F1") + ".." + bb.Max.z.ToString("F1") + " x " + bb.Min.x.ToString("F1") + ".." + bb.Max.x.ToString("F1") + " y " + bb.Min.y.ToString("F1") + ".." + bb.Max.y.ToString("F1"));
                    }
                }
                catch (Exception e) { Trace("Deck corners hull piece log: " + e.Message); }
                Vector3[] points = null; bool exact = false; float width = 0.01f;
                bool sizeOk = ColliderLengthOk(unit, obp, shipT, hull);
                if (!sizeOk) { if (_why == null) _why = "hull collider length check failed"; }
                else
                {
                    _why = null;
                    try { exact = LocalPoints(shipT, hull, out points, out width); }
                    catch (Exception e) { Trace("Deck corners LocalPoints '" + SafeName(unit) + "': " + e); _why = "exception in LocalPoints: " + e.Message; exact = false; }
                }
                if (!exact)
                {
                    string msg = "Deck corners: '" + SafeName(unit) + "' hull mesh rejected as invalid - " + (_why ?? "unknown reason") + " [hull pieces: " + hull.Count + "]";
                    Trace(msg);
                    if (_warnedOnce.Add("rejected:" + SafeName(unit))) Warn(msg);
                }
                sp.Exact = exact; sp.Points = exact ? points : null; sp.Width = width;
                keep = true; return sp;
            }
            catch (Exception e) { Trace("Deck corners Compute: " + e.Message); return null; }
        }

        /// <summary>A hull collider is good when its length is within MaxLengthMismatch of the ini Length. Only when that fails it is judged by the ship's own visible hull model
        /// (the renderers of its hull parts, measured in the ship's frame): the ini Length is often not the model's (Komar 38.6 m for a 25 m boat, Pegasus 34 m for 40 m, Don and Luda 20-25% short). A collider that
        /// covers less than MinCover or more than MaxCover of the model's length is treated as bad (a broken or partial collider mesh in a mod): no points,
        /// old rules, orange overlay. No model length found: the check is skipped.</summary>
        const float MaxLengthMismatch = 0.15f;   // against the ini Length (the first check)
        const float MinCover = 1f - MaxLengthMismatch;   // the same 15% against the model
        const float MaxOver = 1.3f;                      // a collider longer than the length is not a partial one: good up to 1.3 times (Luda I +25%, Don +21%, Pegasus +17% are real)
        const float UnityToMetre = 67.200066f;   // the game's UNITY_TO_METER
        [ThreadStatic] static string _why;   // why the last check rejected the hull mesh (for the log)

        /// <summary>The model's length along the ship's z, metres: the hull parts' meshes (all meshes if no part is called hull), the collider overlay excluded.</summary>
        static bool ModelLength(object unit, Transform shipT, out float metres, out string how)
        {
            metres = 0f; how = "";
            var go = ShipGameObject(unit);
            if (go == null) return false;
            Matrix4x4 worldToShip = shipT.worldToLocalMatrix;
            for (int pass = 0; pass < 2; pass++)
            {
                float zMin = float.PositiveInfinity, zMax = float.NegativeInfinity; int n = 0;
                foreach (var r in go.GetComponentsInChildren<Renderer>(false))
                {
                    if (r == null || !r.enabled || !(r is MeshRenderer || r is SkinnedMeshRenderer) || OverlayObjects.Contains(r.gameObject)) continue;
                    if (pass == 0 && !IsHullPart(r, go)) continue;
                    Mesh mesh = null;
                    var sk = r as SkinnedMeshRenderer;
                    if (sk != null) mesh = sk.sharedMesh;
                    else { var mf = r.GetComponent<MeshFilter>(); if (mf != null) mesh = mf.sharedMesh; }
                    if (mesh == null) continue;
                    Matrix4x4 m = worldToShip * r.transform.localToWorldMatrix;
                    Bounds mb = mesh.bounds;
                    for (int ix = -1; ix <= 1; ix += 2)
                        for (int iy = -1; iy <= 1; iy += 2)
                            for (int iz = -1; iz <= 1; iz += 2)
                            {
                                float z = m.MultiplyPoint3x4(mb.center + Vector3.Scale(mb.extents, new Vector3(ix, iy, iz))).z;
                                zMin = Mathf.Min(zMin, z); zMax = Mathf.Max(zMax, z);
                            }
                    n++;
                }
                if (n > 0 && zMax > zMin)
                {
                    metres = (zMax - zMin) * Mathf.Abs(shipT.lossyScale.z) * UnityToMetre;
                    how = (pass == 0 ? "hull parts" : "all meshes") + ": " + n;
                    return true;
                }
            }
            return false;
        }

        static bool ColliderLengthOk(object unit, object obp, Transform shipT, List<Component> hull)
        {
            try
            {
                var pieces = PieceBoxes(shipT, hull);
                if (pieces.Count == 0) return true;
                float zMin = pieces[0].Min.z, zMax = pieces[0].Max.z;
                foreach (var p in pieces) { zMin = Mathf.Min(zMin, p.Min.z); zMax = Mathf.Max(zMax, p.Max.z); }
                // world units are not metres: the game's METER_TO_UNITY = 0.0148809375 (1 unit = 67.2 m)
                float collLen = (zMax - zMin) * Mathf.Abs(shipT.lossyScale.z) * UnityToMetre;
                float iniLen = 0f;
                var pl = obp.GetType().GetProperty("_length", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pl != null) iniLen = Convert.ToSingle(pl.GetValue(obp, null));
                // 1) as before: the collider is within MaxLengthMismatch of the ini Length -> good
                float iniDiff = iniLen > 0.5f ? (collLen >= iniLen ? 0f : (iniLen - collLen) / iniLen) : 0f;   // too short only: a partial collider is short
                if (iniLen > 0.5f && collLen > iniLen * MaxOver) iniDiff = collLen / iniLen - 1f;
                Trace("Deck corners: hull collider length " + collLen.ToString("F1") + " m, ini length " + iniLen.ToString("F1") + " m (" + (iniDiff * 100f).ToString("F0") + "% off)");
                if (iniLen <= 0.5f || iniDiff <= MaxLengthMismatch) return true;
                // 2) only when that failed: against the visible hull model (the ini Length is often not the model's)
                float modelLen; string how;
                string iniWhy = "hull collider " + collLen.ToString("F1") + " m vs ini length " + iniLen.ToString("F1") + " m (" + (iniDiff * 100f).ToString("F0") + "% off, limit " + (MaxLengthMismatch * 100f).ToString("F0") + "%)";
                if (!ModelLength(unit, shipT, out modelLen, out how))
                {
                    _why = iniWhy + "; the model length is unknown";
                    return false;
                }
                float cover = collLen / modelLen;
                Trace("Deck corners: model length " + modelLen.ToString("F1") + " m (" + how + "); collider covers " + (cover * 100f).ToString("F0") + "% of it");
                if (cover >= MinCover && cover <= MaxOver) return true;
                var sb = new System.Text.StringBuilder();
                sb.Append(iniWhy + " and covers " + (cover * 100f).ToString("F0") + "% of the model (" + modelLen.ToString("F1") + " m, " + how + "; allowed " + (MinCover * 100f).ToString("F0") + ".." + (MaxOver * 100f).ToString("F0") + "%); lossyScale.z " + shipT.lossyScale.z.ToString("F4") + "; pieces:");
                for (int i = 0; i < hull.Count && i < pieces.Count; i++) sb.Append(" '" + hull[i].gameObject.name + "' z " + pieces[i].Min.z.ToString("F3") + ".." + pieces[i].Max.z.ToString("F3") + ";");
                _why = sb.ToString();
                return false;
            }
            catch (Exception e) { Trace("Deck corners ColliderLengthOk: " + e.Message); return true; }
        }

        static string SafeName(object unit)
        {
            try { var go = (unit as Component)?.gameObject; return go != null ? go.name : unit.ToString(); }
            catch { return "?"; }
        }

        // The game's damage-model architecture always has exactly 5 sections (each with its own port/starboard
        // compartment, per Compartments) - a fixed fact of the game, not something read per-ship. Confirmed by
        // the user: the earlier per-ship Compartments._compartmentsCount reflection read was unneeded churn.
        const int Sections = 5;
        const int PointCount = Sections * 2;   // one port/starboard pair per section = 10
        const float InwardShift = 0.25f;       // the points sit this share of their distance from the centreline closer to it than where they were found

        public static GameObject ShipGameObject(object unit)
        {
            try { return (unit as Component)?.gameObject; }
            catch { return null; }
        }

        /// <summary>A hull part: the renderer's own object or any of its parents below the ship's root has "hull" in its name (mods have hull-type submodels).</summary>
        public static bool IsHullPart(Renderer r, GameObject root)
        {
            try
            {
                for (var t = r.transform; t != null && t.gameObject != root; t = t.parent)
                    if (t.name.IndexOf("hull", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            catch { }
            return false;
        }

        static List<Component> HullColliders(object obp)
        {
            var result = new List<Component>();
            var dict = _fMeshNames.GetValue(obp) as IDictionary;
            if (dict == null) return result;
            foreach (DictionaryEntry e in dict)
            {
                string name = e.Key as string;
                if (name == null) continue;
                if (!name.StartsWith("coll_hull", StringComparison.OrdinalIgnoreCase)) continue;
                var mc = e.Value as Component;   // the actual MeshCollider; used only via its Component base and reflection
                if (mc == null) { Trace("Deck corners: hull collider '" + name + "' has no component - skipped."); continue; }
                Mesh mesh = SharedMesh(mc);
                if (mesh != null) result.Add(mc);
                else Trace("Deck corners: hull collider '" + name + "' has no mesh (sharedMesh is null) - skipped.");
            }
            return result;
        }

        public static Mesh SharedMesh(Component mc)
        {
            try { return _pSharedMesh.GetValue(mc, null) as Mesh; }
            catch { return null; }
        }

        struct PieceBox { public Vector3 Min, Max; }

        /// <summary>Every hull piece's own bounds, in shipT's local space (used for the overall hull bounds).</summary>
        static List<PieceBox> PieceBoxes(Transform shipT, List<Component> hull)
        {
            var list = new List<PieceBox>();
            Matrix4x4 worldToShip = shipT.worldToLocalMatrix;
            foreach (var mc in hull)
            {
                Mesh mesh = SharedMesh(mc);
                if (mesh == null) continue;
                Bounds mb = mesh.bounds;
                Matrix4x4 m = worldToShip * mc.transform.localToWorldMatrix;
                Vector3 c = mb.center, e = mb.extents;
                Vector3 mn = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                Vector3 mx = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                for (int ix = -1; ix <= 1; ix += 2)
                    for (int iy = -1; iy <= 1; iy += 2)
                        for (int iz = -1; iz <= 1; iz += 2)
                        {
                            Vector3 p = m.MultiplyPoint3x4(c + Vector3.Scale(e, new Vector3(ix, iy, iz)));
                            mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p);
                        }
                list.Add(new PieceBox { Min = mn, Max = mx });
            }
            return list;
        }

        // ------------------------------------------------------------ exact (mesh-based) point placement

        struct Tri { public Vector3 A, B, C; }

        /// <summary>Every hull piece's own triangles, transformed once into shipT's local space - true, exact mesh
        /// geometry, so DeckCornerAtMesh can put a point exactly on the collider's own real edge. A mesh with Read/Write off is read back from the GPU (TryGpuMesh); this is all-or-nothing for
        /// the whole ship: any hull piece that cannot be read means no points for this ship.</summary>
        static bool TryHullTriangles(Transform shipT, List<Component> hull, out List<Tri> tris)
        {
            tris = new List<Tri>();
            Matrix4x4 worldToShip = shipT.worldToLocalMatrix;
            foreach (var mc in hull)
            {
                Mesh mesh = SharedMesh(mc);
                if (mesh == null) continue;
                Vector3[] v = null; int[] t = null;
                // An unreadable mesh (Read/Write off) still lives in the GPU (the overlay draws it): read its buffers back.
                // CPU access to such a mesh makes Unity write an ERROR to the game's log, so ask first (isReadable).
                if (mesh.isReadable)
                {
                    try { v = mesh.vertices; t = mesh.triangles; }
                    catch (Exception e) { Trace("Deck corners TryHullTriangles (mesh read failed): " + e.Message); }
                }
                else if (!TryGpuMesh(mesh, out v, out t))
                {
                    if (_warnedOnce.Add("unreadable:" + mesh.name))
                        Warn("Deck corners: hull mesh '" + mesh.name + "' is not readable and the GPU read-back failed; no deck points for this ship (old flooding rules).");
                    _why = "mesh '" + mesh.name + "' is not readable (Read/Write off) and the GPU read-back failed"; tris = null; return false;
                }
                if (v == null || t == null) { _why = "mesh '" + mesh.name + "' vertices / triangles could not be read"; tris = null; return false; }
                if (v.Length == 0 || t.Length == 0) { _why = "mesh '" + mesh.name + "' is empty (" + v.Length + " vertices, " + t.Length + " indices)"; tris = null; return false; }
                Matrix4x4 m = worldToShip * mc.transform.localToWorldMatrix;
                var lv = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) lv[i] = m.MultiplyPoint3x4(v[i]);
                for (int i = 0; i + 2 < t.Length; i += 3)
                    tris.Add(new Tri { A = lv[t[i]], B = lv[t[i + 1]], C = lv[t[i + 2]] });
            }
            return true;
        }

        /// <summary>Reads positions and triangle indices of a mesh with Read/Write off straight from its GPU buffers
        /// (Mesh.GetVertexBuffer/GetIndexBuffer + AsyncGPUReadback, waited for synchronously - once per ship selection).
        /// Only Float32 positions and triangle-list submeshes are handled.</summary>
        public static bool TryGpuMesh(Mesh mesh, out Vector3[] verts, out int[] tris)
        {
            verts = null; tris = null;
            GraphicsBuffer vb = null, ib = null;
            try
            {
                if (!mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Position)) return false;
                if (mesh.GetVertexAttributeFormat(UnityEngine.Rendering.VertexAttribute.Position) != UnityEngine.Rendering.VertexAttributeFormat.Float32) { Trace("GPU read: position format is not Float32 in '" + mesh.name + "'"); return false; }
                int stream = mesh.GetVertexAttributeStream(UnityEngine.Rendering.VertexAttribute.Position);
                int offset = mesh.GetVertexAttributeOffset(UnityEngine.Rendering.VertexAttribute.Position);
                int stride = mesh.GetVertexBufferStride(stream);
                int count = mesh.vertexCount;
                vb = mesh.GetVertexBuffer(stream);
                byte[] vbytes = ReadBack(vb);
                if (vbytes == null || vbytes.Length < (long)count * stride) { Trace("GPU read: vertex buffer of '" + mesh.name + "' too small / unreadable"); return false; }
                verts = new Vector3[count];
                for (int i = 0; i < count; i++)
                {
                    int p = i * stride + offset;
                    verts[i] = new Vector3(BitConverter.ToSingle(vbytes, p), BitConverter.ToSingle(vbytes, p + 4), BitConverter.ToSingle(vbytes, p + 8));
                }
                bool idx32 = mesh.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32;
                ib = mesh.GetIndexBuffer();
                byte[] ibytes = ReadBack(ib);
                if (ibytes == null) { Trace("GPU read: index buffer of '" + mesh.name + "' unreadable"); return false; }
                var list = new List<int>();
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    var sm = mesh.GetSubMesh(s);
                    if (sm.topology != MeshTopology.Triangles) continue;
                    for (int k = 0; k < sm.indexCount; k++)
                    {
                        int pos = (sm.indexStart + k) * (idx32 ? 4 : 2);
                        if (pos + (idx32 ? 4 : 2) > ibytes.Length) return false;
                        int ix = idx32 ? BitConverter.ToInt32(ibytes, pos) : BitConverter.ToUInt16(ibytes, pos);
                        list.Add(ix + sm.baseVertex);
                    }
                }
                foreach (int ix in list) if (ix < 0 || ix >= count) { Trace("GPU read: index out of range in '" + mesh.name + "'"); return false; }
                tris = list.ToArray();
                Trace("GPU read of '" + mesh.name + "': " + count + " vertices, " + (tris.Length / 3) + " triangles");
                return tris.Length > 0;
            }
            catch (Exception e) { Trace("GPU read of '" + mesh.name + "' failed: " + e.Message); return false; }
            finally { if (vb != null) vb.Dispose(); if (ib != null) ib.Dispose(); }
        }

        static byte[] ReadBack(GraphicsBuffer src)
        {
            var req = UnityEngine.Rendering.AsyncGPUReadback.Request(src);
            req.WaitForCompletion();
            if (req.hasError) return null;
            return req.GetData<byte>().ToArray();
        }

        // scratch lists reused by DeckCornerAtMesh - this runs only once per ship selection, not per frame
        static readonly List<float> _crossX = new List<float>();
        static readonly List<float> _crossY = new List<float>();

        /// <summary>The port (or starboard) deck corner at longitudinal position z, EXACT: every triangle edge that
        /// actually crosses the z = query plane gives a precise (x, y) there, by linear interpolation along that
        /// edge - so every candidate is a real point on the collider's own surface, not a sample a physics sweep
        /// happened to land near. Two-pass logic, for the same reason (taking the single
        /// most-outboard crossing regardless of height can land below the gunwale wherever the hull is wider
        /// somewhere other than right at the top; taking the single highest crossing regardless of X can land
        /// inboard at a taller secondary feature, such as a raised forecastle): first the true outboard X among
        /// every crossing on this side (edgeX), then, among only the crossings within beamTol of that X, the
        /// highest - the exact corner where that side's wall meets the deck.</summary>
        static bool DeckCornerAtMesh(List<Tri> tris, float z, bool port, float beamTol, out float x, out float y)
        {
            var xs = _crossX; var ys = _crossY; xs.Clear(); ys.Clear();
            for (int i = 0; i < tris.Count; i++)
            {
                var t = tris[i];
                TryCrossing(t.A, t.B, z, port, xs, ys);
                TryCrossing(t.B, t.C, z, port, xs, ys);
                TryCrossing(t.C, t.A, z, port, xs, ys);
            }
            x = 0f; y = 0f;
            if (xs.Count == 0) return false;

            float edgeX = xs[0];
            for (int i = 1; i < xs.Count; i++)
                if (port ? xs[i] < edgeX : xs[i] > edgeX) edgeX = xs[i];

            float bestY = float.NegativeInfinity; float bestX = edgeX; bool found = false;
            for (int i = 0; i < xs.Count; i++)
            {
                if (Mathf.Abs(xs[i] - edgeX) > beamTol) continue;
                if (!found || ys[i] > bestY) { bestY = ys[i]; bestX = xs[i]; found = true; }
            }
            x = bestX; y = bestY;
            return found;
        }

        static bool Corner(List<Tri> tris, float z, bool port, float beamTol, out float x, out float y)
        {
            return Method == 1 ? DeckCornerEnvelope(tris, z, port, beamTol, out x, out y) : DeckCornerAtMesh(tris, z, port, beamTol, out x, out y);
        }

        const float WallSlope = 0.7f;   // Envelope: the side may lean inward up to this much (35 degrees from the vertical, tan) and still count as the same wall

        struct Seg { public float D0, Y0, D1, Y1; }
        static readonly List<Seg> _segs = new List<Seg>();
        static readonly List<float> _sampleY = new List<float>();
        static readonly List<float> _sampleD = new List<float>();

        /// <summary>The deck corner by the outer wall: the cross-section at z is cut into segments (every triangle the plane crosses), the outer
        /// envelope d(y) (distance from the centreline) is taken, and from the Classic corner (the highest point within beamTol of the widest) the
        /// wall is followed upward while the envelope goes on without a jump: it may lean in by WallSlope (a tumblehome), a step inward
        /// at the deck edge or a raised forecastle further inboard ends it. So a hull whose sides lean in above the waterline gets the corner
        /// at the deck, not at its widest point.</summary>
        static bool DeckCornerEnvelope(List<Tri> tris, float z, bool port, float beamTol, out float x, out float y)
        {
            x = 0f; y = 0f;
            _segs.Clear();
            var pts = new Vector2[3];
            float dMax = 0f;
            for (int i = 0; i < tris.Count; i++)
            {
                var t = tris[i];
                int n = 0;
                CrossPoint(t.A, t.B, z, port, pts, ref n);
                CrossPoint(t.B, t.C, z, port, pts, ref n);
                CrossPoint(t.C, t.A, z, port, pts, ref n);
                for (int a = 0; a < n; a++)
                    for (int b = a + 1; b < n; b++)
                    {
                        float d0 = pts[a].x, y0 = pts[a].y, d1 = pts[b].x, y1 = pts[b].y;
                        if (d0 <= 0f && d1 <= 0f) continue;                     // all on the other side
                        if (d0 <= 0f) { float k = d0 / (d0 - d1); y0 = y0 + (y1 - y0) * k; d0 = 0f; }   // cut at the centreline
                        else if (d1 <= 0f) { float k = d1 / (d1 - d0); y1 = y1 + (y0 - y1) * k; d1 = 0f; }
                        _segs.Add(new Seg { D0 = d0, Y0 = y0, D1 = d1, Y1 = y1 });
                        if (d0 > dMax) dMax = d0;
                        if (d1 > dMax) dMax = d1;
                    }
            }
            if (_segs.Count == 0) return false;

            // the heights where the envelope can change: every segment end
            _sampleY.Clear(); _sampleD.Clear();
            for (int i = 0; i < _segs.Count; i++) { _sampleY.Add(_segs[i].Y0); _sampleY.Add(_segs[i].Y1); }
            _sampleY.Sort();
            int w = 0;
            for (int i = 0; i < _sampleY.Count; i++)
                if (w == 0 || _sampleY[i] - _sampleY[w - 1] > 1e-6f) _sampleY[w++] = _sampleY[i];
            _sampleY.RemoveRange(w, _sampleY.Count - w);
            for (int k = 0; k < _sampleY.Count; k++)
            {
                float yy = _sampleY[k], best = -1f;
                for (int i = 0; i < _segs.Count; i++)
                {
                    var s = _segs[i];
                    float lo = Mathf.Min(s.Y0, s.Y1), hi = Mathf.Max(s.Y0, s.Y1);
                    if (yy < lo - 1e-6f || yy > hi + 1e-6f) continue;
                    float d = hi - lo > 1e-7f ? Mathf.Lerp(s.D0, s.D1, Mathf.Clamp01((yy - s.Y0) / (s.Y1 - s.Y0))) : Mathf.Max(s.D0, s.D1);
                    if (d > best) best = d;
                }
                _sampleD.Add(best);
            }

            // the Classic corner: the highest sample within beamTol of the widest
            int start = -1;
            for (int k = 0; k < _sampleY.Count; k++) if (_sampleD[k] >= dMax - beamTol) start = k;
            if (start < 0) return false;
            int top = start;
            for (int k = start + 1; k < _sampleY.Count; k++)
            {
                float dy = _sampleY[k] - _sampleY[k - 1];
                if (_sampleD[k] <= 0f || _sampleD[k - 1] - _sampleD[k] > dy * WallSlope + 1e-5f) break;
                top = k;
            }
            y = _sampleY[top];
            x = port ? -_sampleD[top] : _sampleD[top];
            return true;
        }

        /// <summary>The point where the edge p0-p1 crosses the plane z, as (distance from the centreline towards this side - negative on the other, y).</summary>
        static void CrossPoint(Vector3 p0, Vector3 p1, float z, bool port, Vector2[] pts, ref int n)
        {
            if ((p0.z - z) * (p1.z - z) > 0f || n >= 3) return;
            float dz = p1.z - p0.z;
            float t = Mathf.Abs(dz) > 1e-9f ? (z - p0.z) / dz : 0f;
            float xx = Mathf.Lerp(p0.x, p1.x, t);
            pts[n++] = new Vector2(port ? -xx : xx, Mathf.Lerp(p0.y, p1.y, t));
        }

        static void TryCrossing(Vector3 p0, Vector3 p1, float z, bool port, List<float> xs, List<float> ys)
        {
            float z0 = p0.z, z1 = p1.z;
            if ((z0 - z) * (z1 - z) > 0f) return;   // both endpoints on the same side: this edge doesn't cross z
            float dz = z1 - z0;
            float t = Mathf.Abs(dz) > 1e-9f ? (z - z0) / dz : 0f;
            float x = Mathf.Lerp(p0.x, p1.x, t);
            if (port ? x > 0f : x <= 0f) return;    // the other side
            xs.Add(x); ys.Add(Mathf.Lerp(p0.y, p1.y, t));
        }

        /// <summary>
        /// One port and one starboard point per damage-model section (Sections = 5, so 10 points) in shipT's local space, each at that
        /// section's own centre z (the hull's length split evenly: the game gives only the count and the order of the sections), each the
        /// deck corner of that side at that z, found exactly on the hull collider's mesh (DeckCornerAtMesh) and moved InwardShift closer to the
        /// centreline. There is no approximate fallback: a ship whose hull meshes are not readable (Read/Write off) or where a corner is not
        /// found has no points (returns false) and keeps the old list/trim rules.
        /// </summary>
        static bool LocalPoints(Transform shipT, List<Component> hull, out Vector3[] points, out float width)
        {
            points = null; width = 0.01f;
            var pieces = PieceBoxes(shipT, hull);
            if (pieces.Count == 0) { _why = "no hull piece has a mesh"; return false; }
            Vector3 bMin = pieces[0].Min, bMax = pieces[0].Max;
            foreach (var p in pieces) { bMin = Vector3.Min(bMin, p.Min); bMax = Vector3.Max(bMax, p.Max); }
            float zBow = bMin.z, zStern = bMax.z;
            // the lateral tolerance for "still at the true edge, not a separate, taller feature further inboard": a slice of the ship's beam
            float beamTol = Mathf.Max(1e-4f, (bMax.x - bMin.x) * 0.03f);

            List<Tri> tris;
            if (!TryHullTriangles(shipT, hull, out tris)) { if (_why == null) _why = "hull triangles could not be read"; return false; }
            if (tris.Count == 0) { _why = "hull meshes have no triangles"; return false; }

            var list = new List<Vector3>(PointCount);
            for (int i = 0; i < Sections; i++)
            {
                float z = zBow + (zStern - zBow) * (i + 0.5f) / Sections;
                float xp, yp, xs, ys;
                bool okP = Corner(tris, z, true, beamTol, out xp, out yp), okS = Corner(tris, z, false, beamTol, out xs, out ys);
                if (!okP || !okS)
                {
                    _why = "no deck corner at section " + (i + 1) + "/" + Sections + " (z " + z.ToString("F3") + "): " + (!okP && !okS ? "neither side" : !okP ? "port side" : "starboard side") +
                           " has no triangle edge crossing that z (hull z " + zBow.ToString("F3") + ".." + zStern.ToString("F3") + ", x " + bMin.x.ToString("F3") + ".." + bMax.x.ToString("F3") + ", y " + bMin.y.ToString("F3") + ".." + bMax.y.ToString("F3") + ", " + tris.Count + " triangles)";
                    return false;
                }
                list.Add(new Vector3(xp * (1f - InwardShift), yp, z));
                list.Add(new Vector3(xs * (1f - InwardShift), ys, z));
            }
            points = list.ToArray();
            width = Mathf.Clamp((bMax - bMin).magnitude * 0.004f, 0.001f, 0.05f);
            return true;
        }

        static float _sea = float.NaN; static bool _seaTried;
        /// <summary>The flat sea level (no waves): Ocean.Instance.level (the Ceto ocean's own level) if the type has it, else 0.
        /// Written to the trace once, with how it was found.</summary>
        public static float SeaLevel()
        {
            if (!float.IsNaN(_sea)) return _sea;
            if (_seaTried) return 0f;
            _seaTried = true;
            try
            {
                object inst = _pOceanInstance == null ? null : _pOceanInstance.GetValue(null, null);
                if (inst != null)
                {
                    const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    foreach (var name in new[] { "level", "Level", "SeaLevel", "seaLevel" })
                    {
                        var f = inst.GetType().GetField(name, all); var pr = inst.GetType().GetProperty(name, all);
                        object v = f != null ? f.GetValue(inst) : pr != null && pr.GetIndexParameters().Length == 0 ? pr.GetValue(inst, null) : null;
                        if (v is float) { _sea = (float)v; Trace("Sea level (flat) from Ocean." + name + " = " + _sea.ToString("0.###")); return _sea; }
                    }
                    Trace("Sea level: Ocean has no level member, taken as 0");
                }
            }
            catch (Exception e) { Trace("Sea level: " + e.Message); }
            _sea = 0f;
            return _sea;
        }

        public static float QueryWave(float x, float z)
        {
            if (_pOceanInstance == null || _mQueryWaves == null) return float.NaN;
            try
            {
                object inst = _pOceanInstance.GetValue(null, null);
                if (inst == null) return float.NaN;
                return (float)_mQueryWaves.Invoke(inst, new object[] { x, z, true });
            }
            catch { return float.NaN; }
        }
    }
}
