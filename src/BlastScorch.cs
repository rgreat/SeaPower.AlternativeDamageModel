using System;
using System.Reflection;
using UnityEngine;

namespace AlternativeDamageModel
{
    /// <summary>
    /// [FireAndFlooding] BlastScorch: the soot of a fire (the game's FireDamage decals, three projections per fire point) is also left by the blast of a magazine.
    ///
    /// The game makes the soot of a fire point only 20 s after its fire got to Moderate / Severe, then fades it in (Compartments.UpdateFireDecals). Here, right after the explosion of a
    /// magazine, the same decals are made for the fire points of its section (a strong blast: also the neighbouring sections) and put into the game's own slot of that point
    /// (Compartments._fireDecal), so the game's loop and ResetFireDecals (repairs, the end of the mission) treat them as the fire's. Strong blast = full soot at once; a weaker one
    /// starts part of the way, and the game's loop (when the fire there is Moderate or Severe) finishes the fade. No timer, no scan: it runs once, from the explosion hook.
    /// </summary>
    static class BlastScorch
    {
        public static bool On = true;
        public const float Weakest = 20f;   // blast power: below it no soot
        public const float Full = 110f;     // from it: full soot at once, and in the neighbouring sections too

        static bool _tried, _ok;
        static Type _tComps, _tFd;
        static FieldInfo _fDecals, _fCount, _fDisp, _fBounds, _fBase, _fObp, _fPositions;
        static FieldInfo _fSet, _fStarted, _fFadeElapsed, _fDone, _fStartElapsed;
        static FieldInfo _fUp, _fPort, _fStar, _fUpSd, _fPortSd, _fStarSd;
        static FieldInfo _gDamage, _gClass, _gFadeTime;
        static object _decals;               // DecalsManager.Instance (resolved on every use: the instance changes with the scene)
        static PropertyInfo _pDecalsInst;
        static MethodInfo _mCreate;
        static MemberInfo _mMaterial;
        static Type _tSd;

        static bool Init(object comps)
        {
            if (_tried) return _ok;
            _tried = true;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            try
            {
                _tComps = comps.GetType(); var asm = _tComps.Assembly;
                _fDecals = _tComps.GetField("_fireDecal", all); _fCount = _tComps.GetField("_firesCount", all); _fDisp = _tComps.GetField("_displacement", all);
                _fBounds = _tComps.GetField("_bounds", all); _fBase = _tComps.GetField("_baseObject", all); _fObp = _tComps.GetField("_obp", all);
                if (_fDecals == null || _fCount == null || _fDisp == null || _fBounds == null || _fBase == null || _fObp == null) { Fail("fields of Compartments"); return false; }
                _fPositions = _fObp.FieldType.GetField("_compartmentEffectPositions", all);
                _tFd = _fDecals.FieldType.GetElementType();
                _fSet = _tFd.GetField("_isFireDecalSet", all); _fStarted = _tFd.GetField("_hasFireDecalTimerStarted", all); _fFadeElapsed = _tFd.GetField("_fireFadingTimeElapsed", all);
                _fDone = _tFd.GetField("_isFireDecalFadingDone", all); _fStartElapsed = _tFd.GetField("_fireStartTimeElapsed", all);
                _fUp = _tFd.GetField("_decalUpFading", all); _fPort = _tFd.GetField("_decalPortFading", all); _fStar = _tFd.GetField("_decalStarboardFading", all);
                _fUpSd = _tFd.GetField("_decalUpFadingSD", all); _fPortSd = _tFd.GetField("_decalPortFadingSD", all); _fStarSd = _tFd.GetField("_decalStarboardFadingSD", all);
                var tG = asm.GetType("SeaPower.Globals"); var tDm = asm.GetType("SeaPower.Decals.DecalsManager") ?? asm.GetType("SeaPower.DecalsManager"); var tSg = asm.GetType("SeaPower.Singleton`1");
                _gDamage = tG == null ? null : tG.GetField("_damageValues", all);
                var tDv = _gDamage == null ? null : _gDamage.FieldType;
                _gClass = tDv == null ? null : tDv.GetField("_fireDecalClass", all); _gFadeTime = tDv == null ? null : tDv.GetField("_fireDecalFadeTime", all);
                _pDecalsInst = tDm == null || tSg == null ? null : tSg.MakeGenericType(tDm).GetProperty("Instance", all);
                if (tDm != null)
                    foreach (var m in tDm.GetMethods(all))
                        if (m.Name == "createDecalFromClass" && m.GetParameters().Length == 6 && m.GetParameters()[3].ParameterType == typeof(Vector3)) _mCreate = m;
                if (_gClass == null || _gFadeTime == null || _pDecalsInst == null || _mCreate == null || _fSet == null || _fStarted == null || _fFadeElapsed == null || _fDone == null ||
                    _fUp == null || _fPort == null || _fStar == null || _fUpSd == null || _fPortSd == null || _fStarSd == null || _fPositions == null)
                { Fail("decal members"); return false; }
                _tSd = _fUpSd.FieldType;
                _mMaterial = (MemberInfo)_tSd.GetProperty("material", all) ?? _tSd.GetField("material", all);
                if (_mMaterial == null) { Fail("UltimateDecal.material"); return false; }
                _ok = true;
            }
            catch (Exception e) { Fail(e.Message); }
            return _ok;
        }

        static void Fail(string what) { SectionEffects.Trace("Blast soot is off (game members not found: " + what + ")"); _ok = false; }

        // The fire point (0..firesCount-1) of a section, the way Compartments.UpdateFireState folds the five sections into the ship's fire points.
        static int PointOf(int section, int count, float displacement)
        {
            if (count <= 1 || displacement < 159f) return 0;
            if (displacement < 900f) return section <= 2 ? 0 : 1;
            return section <= 1 ? 0 : section == 2 ? 1 : 2;
        }

        /// <summary>After the explosion of a magazine of the given section with this power: soot on the fire points of the section (and, for a strong blast, of the neighbours).</summary>
        public static void After(object comps, int section, float power)
        {
            if (!On || comps == null || section < 0 || power < Weakest || !Init(comps)) return;
            try
            {
                float alpha = Mathf.Clamp01((power - Weakest) / (Full - Weakest));
                int count = Convert.ToInt32(_fCount.GetValue(comps)); float disp = Convert.ToSingle(_fDisp.GetValue(comps));
                if (count <= 0) return;
                var done = new bool[count];
                for (int s = section - (alpha >= 1f ? 1 : 0); s <= section + (alpha >= 1f ? 1 : 0); s++)
                {
                    if (s < 0 || s > 4) continue;
                    int p = PointOf(s, count, disp);
                    if (p >= count || done[p]) continue;
                    done[p] = true;
                    Scorch(comps, p, alpha);
                }
            }
            catch (Exception e) { SectionEffects.Trace("BlastScorch.After: " + e.Message); }
        }

        static void Scorch(object comps, int p, float alpha)
        {
            var arr = _fDecals.GetValue(comps) as Array;
            if (arr == null || p >= arr.Length) return;
            object fd = arr.GetValue(p);                       // a boxed copy of the struct; put back with SetValue
            float fade = Math.Max(0.1f, Convert.ToSingle(_gFadeTime.GetValue(_gDamage.GetValue(null))));
            if (!(bool)_fSet.GetValue(fd))
            {
                var bo = _fBase.GetValue(comps) as Component; if (bo == null) return;
                var size = ((Bounds)_fBounds.GetValue(comps)).size;
                var scale = new Vector3(size.z / 3f, size.x, size.y);   // as the game sizes it
                var pos = ((Vector3[])_fPositions.GetValue(_fObp.GetValue(comps)))[p];
                string cls = _gClass.GetValue(_gDamage.GetValue(null)) as string;
                var dm = _pDecalsInst.GetValue(null, null);
                if (dm == null || string.IsNullOrEmpty(cls)) return;
                Make(dm, cls, pos, bo.transform.right, scale, bo.transform, fd, _fStar, _fStarSd);
                Make(dm, cls, pos, -bo.transform.right, scale, bo.transform, fd, _fPort, _fPortSd);
                Make(dm, cls, pos, bo.transform.up, scale, bo.transform, fd, _fUp, _fUpSd);
                _fSet.SetValue(fd, true); _fStarted.SetValue(fd, true);
                _fFadeElapsed.SetValue(fd, 0f); _fDone.SetValue(fd, false);
            }
            else if ((bool)_fDone.GetValue(fd)) return;        // the fire's soot is already full
            float elapsed = Math.Max(Convert.ToSingle(_fFadeElapsed.GetValue(fd)), alpha * fade);
            bool full = alpha >= 1f;
            _fFadeElapsed.SetValue(fd, full ? fade : elapsed);
            _fDone.SetValue(fd, full);
            float a = full ? 1f : Mathf.Clamp01(elapsed / fade);
            SetAlpha(_fStarSd.GetValue(fd), a); SetAlpha(_fPortSd.GetValue(fd), a); SetAlpha(_fUpSd.GetValue(fd), a);
            arr.SetValue(fd, p);
            SectionEffects.Trace("Blast soot: fire point " + (p + 1) + " of " + arr.Length + ", " + (a * 100f).ToString("0") + "%");
        }

        static void Make(object dm, string cls, Vector3 pos, Vector3 dir, Vector3 scale, Transform parent, object fd, FieldInfo fGo, FieldInfo fSd)
        {
            var go = _mCreate.Invoke(dm, new object[] { cls, Vector3.zero, dir, scale, parent, true }) as GameObject;
            if (go == null) return;
            go.transform.localPosition = pos;
            fGo.SetValue(fd, go);
            fSd.SetValue(fd, go.GetComponent(_tSd));
        }

        static void SetAlpha(object sd, float a)
        {
            if (sd == null) return;
            var m = _mMaterial is PropertyInfo ? ((PropertyInfo)_mMaterial).GetValue(sd, null) as Material : ((FieldInfo)_mMaterial).GetValue(sd) as Material;
            if (m == null) return;
            var c = m.color; c.a = a; m.color = c;
        }
    }
}
