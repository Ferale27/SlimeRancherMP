using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using UnityEngine;

namespace SlimeRancherMP.Core
{
    /// <summary>
    /// Cached lookup registry for scene world objects keyed by (InstanceId, ObjectId).
    /// Backed directly by Slime Rancher's GameModel dictionaries (O(1), includes hibernated/inactive objects)
    /// with FindObjectsOfType retained only as a cold fallback if a model lacks a bound GameObject.
    /// </summary>
    public static class SceneRegistry
    {
        private struct SceneKey : IEquatable<SceneKey>
        {
            public readonly string InstanceId;
            public readonly string Id;

            public SceneKey(string instanceId, string id)
            {
                InstanceId = SessionIdentity.NormalizeInstanceId(instanceId);
                Id = id ?? string.Empty;
            }

            public bool Equals(SceneKey other)
            {
                return string.Equals(InstanceId, other.InstanceId, StringComparison.Ordinal)
                    && string.Equals(Id, other.Id, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is SceneKey && Equals((SceneKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h1 = InstanceId != null ? InstanceId.GetHashCode() : 0;
                    int h2 = Id != null ? Id.GetHashCode() : 0;
                    return (h1 * 397) ^ h2;
                }
            }
        }

        private static readonly FieldInfo SiloModelField = AccessTools.Field(typeof(SiloStorage), "model");
        private static readonly FieldInfo LandPlotGameObjField = AccessTools.Field(typeof(LandPlotModel), "gameObj");
        private static readonly FieldInfo GadgetSiteModelField = AccessTools.Field(typeof(GadgetSite), "model");
        private static readonly FieldInfo GadgetSiteParticipantField = AccessTools.Field(typeof(GadgetSiteModel), "participant");
        private static readonly FieldInfo AccessDoorGameObjField = AccessTools.Field(typeof(AccessDoorModel), "gameObj");
        private static readonly FieldInfo GordoGameObjField = AccessTools.Field(typeof(GordoModel), "gameObj");
        private static readonly FieldInfo TreasurePodGameObjField = AccessTools.Field(typeof(TreasurePodModel), "gameObj");
        private static readonly FieldInfo PuzzleSlotGameObjField = AccessTools.Field(typeof(PuzzleSlotModel), "gameObj");
        private static readonly FieldInfo OasisGameObjField = AccessTools.Field(typeof(OasisModel), "gameObj");
        private static readonly FieldInfo SwitchGameObjField = AccessTools.Field(typeof(MasterSwitchModel), "gameObj");

        private static readonly Dictionary<SceneKey, LandPlotLocation> _plots = new Dictionary<SceneKey, LandPlotLocation>();
        private static readonly Dictionary<SceneKey, GadgetSite> _gadgetSites = new Dictionary<SceneKey, GadgetSite>();
        private static readonly Dictionary<SceneKey, AccessDoor> _doors = new Dictionary<SceneKey, AccessDoor>();
        private static readonly Dictionary<SceneKey, GordoEat> _gordos = new Dictionary<SceneKey, GordoEat>();
        private static readonly Dictionary<SceneKey, TreasurePod> _pods = new Dictionary<SceneKey, TreasurePod>();
        private static readonly Dictionary<SceneKey, PuzzleSlot> _puzzleSlots = new Dictionary<SceneKey, PuzzleSlot>();
        private static readonly Dictionary<SceneKey, Oasis> _oases = new Dictionary<SceneKey, Oasis>();
        private static readonly Dictionary<SceneKey, WorldStateMasterSwitch> _switches = new Dictionary<SceneKey, WorldStateMasterSwitch>();
        private static readonly Dictionary<SceneKey, List<SiloStorage>> _silosByPlot = new Dictionary<SceneKey, List<SiloStorage>>();
        private static readonly Dictionary<SceneKey, SlimeFeeder> _feedersByPlot = new Dictionary<SceneKey, SlimeFeeder>();
        private static readonly List<SceneKey> _keysToRemoveScratch = new List<SceneKey>(64);

        private static bool _indexed;
        private static float _lastRebuildTime = -100f;
        private static float _lastDynamicRefreshTime = -100f;
        private const float RebuildCooldownSeconds = 3.0f;
        private const float DynamicRefreshCooldownSeconds = 1.0f;

        private static GameModel GetGameModel()
        {
            return SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
        }

        public static void Invalidate()
        {
            _indexed = false;
            _lastRebuildTime = -100f;
            _lastDynamicRefreshTime = -100f;
            _plots.Clear();
            _gadgetSites.Clear();
            _doors.Clear();
            _gordos.Clear();
            _pods.Clear();
            _puzzleSlots.Clear();
            _oases.Clear();
            _switches.Clear();
            _silosByPlot.Clear();
            _feedersByPlot.Clear();
        }

        public static void RebuildIfNeeded()
        {
            if (_indexed) return;
            float now = Time.realtimeSinceStartup;
            if ((now - _lastRebuildTime) < RebuildCooldownSeconds) return;
            RebuildNow();
        }

        private static bool TryRebuildWithCooldown()
        {
            float now = Time.realtimeSinceStartup;
            if ((now - _lastRebuildTime) < RebuildCooldownSeconds) return false;
            RebuildNow();
            return true;
        }

        private static bool TryRefreshDynamicWithCooldown(string instanceId)
        {
            float now = Time.realtimeSinceStartup;
            if ((now - _lastDynamicRefreshTime) < DynamicRefreshCooldownSeconds) return false;
            RefreshPlotDynamicChildren(instanceId);
            return true;
        }

        public static void RebuildNow()
        {
            Invalidate();
            string inst = SessionIdentity.NormalizeInstanceId(SessionIdentity.LocalInstanceId);
            GameModel gm = GetGameModel();

            _lastRebuildTime = Time.realtimeSinceStartup;
            _lastDynamicRefreshTime = _lastRebuildTime;

            try
            {
                if (gm != null)
                {
                    PopulateFromGameModel(gm, inst);
                    _indexed = true;
                }
                else
                {
                    PopulateFromSceneScanFallback(inst);
                    _indexed = (_plots.Count + _gadgetSites.Count + _doors.Count + _gordos.Count + _pods.Count + _puzzleSlots.Count + _oases.Count + _switches.Count) > 0;
                }
            }
            catch (Exception ex)
            {
                _indexed = false;
                if (Plugin.Log != null)
                {
                    Plugin.Log.LogWarning("[SRMP] SceneRegistry.RebuildNow fallo (reintento en " + RebuildCooldownSeconds + "s): " + ex.Message);
                }
            }
        }

        private static void PopulateFromGameModel(GameModel gm, string inst)
        {
            Dictionary<string, LandPlotModel> plots = gm.AllLandPlots();
            if (plots != null)
            {
                foreach (KeyValuePair<string, LandPlotModel> kv in plots)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    LandPlotLocation loc = ResolvePlotLocation(kv.Value);
                    if (loc != null)
                    {
                        SceneKey key = new SceneKey(inst, kv.Key);
                        _plots[key] = loc;
                        IndexPlotDynamicChildren(key, loc);
                    }
                }
            }

            Dictionary<string, GadgetSiteModel> sites = gm.AllGadgetSites();
            if (sites != null)
            {
                foreach (KeyValuePair<string, GadgetSiteModel> kv in sites)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    GadgetSite site = ResolveGadgetSite(kv.Value);
                    if (site != null) _gadgetSites[new SceneKey(inst, kv.Key)] = site;
                }
            }

            PopulateDictFromModel(gm.AllDoors(), AccessDoorGameObjField, inst, _doors);
            PopulateDictFromModel(gm.AllGordos(), GordoGameObjField, inst, _gordos);
            PopulateDictFromModel(gm.AllPods(), TreasurePodGameObjField, inst, _pods);
            PopulateDictFromModel(gm.AllSlots(), PuzzleSlotGameObjField, inst, _puzzleSlots);
            PopulateDictFromModel(gm.AllOases(), OasisGameObjField, inst, _oases);
            PopulateDictFromModel(gm.AllSwitches(), SwitchGameObjField, inst, _switches);
        }

        private static void PopulateDictFromModel<TModel, TComp>(
            Dictionary<string, TModel> source,
            FieldInfo gameObjField,
            string inst,
            Dictionary<SceneKey, TComp> target) where TComp : Component
        {
            if (source == null) return;
            foreach (KeyValuePair<string, TModel> kv in source)
            {
                if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                TComp comp = ResolveComponent<TComp>(gameObjField, kv.Value);
                if (comp != null) target[new SceneKey(inst, kv.Key)] = comp;
            }
        }

        private static void PopulateFromSceneScanFallback(string inst)
        {
            LandPlotLocation[] plots = UnityEngine.Object.FindObjectsOfType<LandPlotLocation>();
            for (int i = 0; i < plots.Length; i++)
            {
                if (plots[i] != null && !string.IsNullOrEmpty(plots[i].id))
                {
                    SceneKey key = new SceneKey(inst, plots[i].id);
                    _plots[key] = plots[i];
                    IndexPlotDynamicChildren(key, plots[i]);
                }
            }

            GadgetSite[] sites = UnityEngine.Object.FindObjectsOfType<GadgetSite>();
            for (int i = 0; i < sites.Length; i++)
            {
                string sid = GetGadgetSiteId(sites[i]);
                if (!string.IsNullOrEmpty(sid))
                    _gadgetSites[new SceneKey(inst, sid)] = sites[i];
            }

            AccessDoor[] doors = UnityEngine.Object.FindObjectsOfType<AccessDoor>();
            for (int i = 0; i < doors.Length; i++)
                if (doors[i] != null && !string.IsNullOrEmpty(doors[i].id))
                    _doors[new SceneKey(inst, doors[i].id)] = doors[i];

            GordoEat[] gordos = UnityEngine.Object.FindObjectsOfType<GordoEat>();
            for (int i = 0; i < gordos.Length; i++)
                if (gordos[i] != null && !string.IsNullOrEmpty(gordos[i].id))
                    _gordos[new SceneKey(inst, gordos[i].id)] = gordos[i];

            TreasurePod[] pods = UnityEngine.Object.FindObjectsOfType<TreasurePod>();
            for (int i = 0; i < pods.Length; i++)
                if (pods[i] != null && !string.IsNullOrEmpty(pods[i].id))
                    _pods[new SceneKey(inst, pods[i].id)] = pods[i];

            PuzzleSlot[] slots = UnityEngine.Object.FindObjectsOfType<PuzzleSlot>();
            for (int i = 0; i < slots.Length; i++)
                if (slots[i] != null && !string.IsNullOrEmpty(slots[i].id))
                    _puzzleSlots[new SceneKey(inst, slots[i].id)] = slots[i];

            Oasis[] oases = UnityEngine.Object.FindObjectsOfType<Oasis>();
            for (int i = 0; i < oases.Length; i++)
                if (oases[i] != null && !string.IsNullOrEmpty(oases[i].id))
                    _oases[new SceneKey(inst, oases[i].id)] = oases[i];

            WorldStateMasterSwitch[] switches = UnityEngine.Object.FindObjectsOfType<WorldStateMasterSwitch>();
            for (int i = 0; i < switches.Length; i++)
                if (switches[i] != null && !string.IsNullOrEmpty(switches[i].id))
                    _switches[new SceneKey(inst, switches[i].id)] = switches[i];
        }

        private static T ResolveComponent<T>(FieldInfo gameObjField, object model) where T : Component
        {
            if (gameObjField == null || model == null) return null;
            try
            {
                GameObject go = gameObjField.GetValue(model) as GameObject;
                if (go == null) return null;
                T comp = go.GetComponent<T>();
                if (comp == null) comp = go.GetComponentInChildren<T>(true);
                return comp;
            }
            catch
            {
                return null;
            }
        }

        private static LandPlotLocation ResolvePlotLocation(LandPlotModel lpm)
        {
            if (LandPlotGameObjField == null || lpm == null) return null;
            try
            {
                GameObject go = LandPlotGameObjField.GetValue(lpm) as GameObject;
                if (go == null) return null;
                LandPlotLocation loc = go.GetComponent<LandPlotLocation>();
                if (loc == null) loc = go.GetComponentInParent<LandPlotLocation>();
                return loc;
            }
            catch
            {
                return null;
            }
        }

        private static GadgetSite ResolveGadgetSite(GadgetSiteModel gsm)
        {
            if (gsm == null) return null;
            try
            {
                if (gsm.transform != null)
                {
                    GadgetSite site = gsm.transform.GetComponent<GadgetSite>();
                    if (site != null) return site;
                }
                if (GadgetSiteParticipantField != null)
                {
                    GadgetSite site = GadgetSiteParticipantField.GetValue(gsm) as GadgetSite;
                    if (site != null) return site;
                }
            }
            catch { }
            return null;
        }

        private static void IndexPlotDynamicChildren(SceneKey key, LandPlotLocation loc)
        {
            if (loc == null) return;

            SiloStorage[] silos = loc.GetComponentsInChildren<SiloStorage>(true);
            if (silos != null && silos.Length > 0)
            {
                List<SiloStorage> list = new List<SiloStorage>(silos.Length);
                for (int i = 0; i < silos.Length; i++)
                {
                    if (silos[i] != null) list.Add(silos[i]);
                }
                if (list.Count > 0) _silosByPlot[key] = list;
                else _silosByPlot.Remove(key);
            }
            else
            {
                _silosByPlot.Remove(key);
            }

            SlimeFeeder feeder = loc.GetComponentInChildren<SlimeFeeder>(true);
            if (feeder != null) _feedersByPlot[key] = feeder;
            else _feedersByPlot.Remove(key);
        }

        private static void ClearKeysForInstance<TVal>(Dictionary<SceneKey, TVal> dict, string inst)
        {
            _keysToRemoveScratch.Clear();
            foreach (SceneKey k in dict.Keys)
            {
                if (string.Equals(k.InstanceId, inst, StringComparison.Ordinal))
                {
                    _keysToRemoveScratch.Add(k);
                }
            }
            for (int i = 0; i < _keysToRemoveScratch.Count; i++)
            {
                dict.Remove(_keysToRemoveScratch[i]);
            }
            _keysToRemoveScratch.Clear();
        }

        public static void RefreshPlotDynamicChildren(string instanceId)
        {
            _lastDynamicRefreshTime = Time.realtimeSinceStartup;
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);
            ClearKeysForInstance(_silosByPlot, inst);
            ClearKeysForInstance(_feedersByPlot, inst);

            // In Layer 1/2, GameModel reflects the currently loaded local instance only
            if (!string.Equals(inst, SessionIdentity.LocalInstanceId, StringComparison.Ordinal))
            {
                return;
            }

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, LandPlotModel> plots = gm.AllLandPlots();
                if (plots != null && plots.Count > 0)
                {
                    foreach (KeyValuePair<string, LandPlotModel> kv in plots)
                    {
                        if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                        LandPlotLocation loc = ResolvePlotLocation(kv.Value);
                        if (loc != null)
                        {
                            SceneKey key = new SceneKey(inst, kv.Key);
                            _plots[key] = loc;
                            IndexPlotDynamicChildren(key, loc);
                        }
                    }
                    return;
                }
            }

            SiloStorage[] silos = UnityEngine.Object.FindObjectsOfType<SiloStorage>();
            for (int i = 0; i < silos.Length; i++)
            {
                SiloStorage s = silos[i];
                if (s == null) continue;
                string pid = GetPlotIdForSilo(s);
                if (string.IsNullOrEmpty(pid)) continue;
                SceneKey key = new SceneKey(inst, pid);
                List<SiloStorage> list;
                if (!_silosByPlot.TryGetValue(key, out list))
                {
                    list = new List<SiloStorage>(2);
                    _silosByPlot[key] = list;
                }
                list.Add(s);
            }

            SlimeFeeder[] feeders = UnityEngine.Object.FindObjectsOfType<SlimeFeeder>();
            for (int i = 0; i < feeders.Length; i++)
            {
                SlimeFeeder f = feeders[i];
                if (f == null) continue;
                LandPlotLocation loc = f.GetComponentInParent<LandPlotLocation>();
                if (loc != null && !string.IsNullOrEmpty(loc.id))
                {
                    _feedersByPlot[new SceneKey(inst, loc.id)] = f;
                }
            }
        }

        private static TComp GetOrResolve<TModel, TComp>(
            string instanceId,
            string id,
            Dictionary<SceneKey, TComp> cache,
            Dictionary<string, TModel> modelDict,
            FieldInfo gameObjField) where TComp : Component
        {
            if (string.IsNullOrEmpty(id)) return null;
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (!string.Equals(inst, SessionIdentity.LocalInstanceId, StringComparison.Ordinal))
            {
                return null;
            }

            RebuildIfNeeded();
            SceneKey key = new SceneKey(inst, id);
            TComp comp;
            if (cache.TryGetValue(key, out comp) && comp != null) return comp;

            if (modelDict != null)
            {
                TModel model;
                if (modelDict.TryGetValue(id, out model) && model != null)
                {
                    comp = ResolveComponent<TComp>(gameObjField, model);
                    if (comp != null)
                    {
                        cache[key] = comp;
                        return comp;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return cache.TryGetValue(key, out comp) ? comp : null;
            }
            return null;
        }

        public static LandPlotLocation GetPlotLocation(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (!string.Equals(inst, SessionIdentity.LocalInstanceId, StringComparison.Ordinal)) return null;

            RebuildIfNeeded();
            SceneKey key = new SceneKey(inst, plotId);
            LandPlotLocation loc;
            if (_plots.TryGetValue(key, out loc) && loc != null) return loc;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, LandPlotModel> plots = gm.AllLandPlots();
                LandPlotModel lpm;
                if (plots != null && plots.TryGetValue(plotId, out lpm) && lpm != null)
                {
                    loc = ResolvePlotLocation(lpm);
                    if (loc != null)
                    {
                        _plots[key] = loc;
                        IndexPlotDynamicChildren(key, loc);
                        return loc;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _plots.TryGetValue(key, out loc) ? loc : null;
            }
            return null;
        }

        public static GadgetSite GetGadgetSite(string instanceId, string siteId)
        {
            if (string.IsNullOrEmpty(siteId)) return null;
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (!string.Equals(inst, SessionIdentity.LocalInstanceId, StringComparison.Ordinal)) return null;

            RebuildIfNeeded();
            SceneKey key = new SceneKey(inst, siteId);
            GadgetSite site;
            if (_gadgetSites.TryGetValue(key, out site) && site != null) return site;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, GadgetSiteModel> sites = gm.AllGadgetSites();
                GadgetSiteModel gsm;
                if (sites != null && sites.TryGetValue(siteId, out gsm) && gsm != null)
                {
                    site = ResolveGadgetSite(gsm);
                    if (site != null)
                    {
                        _gadgetSites[key] = site;
                        return site;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _gadgetSites.TryGetValue(key, out site) ? site : null;
            }
            return null;
        }

        public static AccessDoor GetDoor(string instanceId, string doorId)
        {
            GameModel gm = GetGameModel();
            return GetOrResolve(instanceId, doorId, _doors, gm != null ? gm.AllDoors() : null, AccessDoorGameObjField);
        }

        public static GordoEat GetGordo(string instanceId, string gordoId)
        {
            GameModel gm = GetGameModel();
            return GetOrResolve(instanceId, gordoId, _gordos, gm != null ? gm.AllGordos() : null, GordoGameObjField);
        }

        public static TreasurePod GetPod(string instanceId, string podId)
        {
            GameModel gm = GetGameModel();
            return GetOrResolve(instanceId, podId, _pods, gm != null ? gm.AllPods() : null, TreasurePodGameObjField);
        }

        public static PuzzleSlot GetPuzzleSlot(string instanceId, string slotId)
        {
            GameModel gm = GetGameModel();
            return GetOrResolve(instanceId, slotId, _puzzleSlots, gm != null ? gm.AllSlots() : null, PuzzleSlotGameObjField);
        }

        public static Oasis GetOasis(string instanceId, string oasisId)
        {
            GameModel gm = GetGameModel();
            return GetOrResolve(instanceId, oasisId, _oases, gm != null ? gm.AllOases() : null, OasisGameObjField);
        }

        public static WorldStateMasterSwitch GetSwitch(string instanceId, string switchId)
        {
            GameModel gm = GetGameModel();
            return GetOrResolve(instanceId, switchId, _switches, gm != null ? gm.AllSwitches() : null, SwitchGameObjField);
        }

        public static List<SiloStorage> GetSilosForPlot(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (!string.Equals(inst, SessionIdentity.LocalInstanceId, StringComparison.Ordinal)) return null;

            RebuildIfNeeded();
            SceneKey key = new SceneKey(inst, plotId);
            List<SiloStorage> list;
            if (_silosByPlot.TryGetValue(key, out list) && list != null && list.Count > 0)
            {
                bool allValid = true;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] == null) { allValid = false; break; }
                }
                if (allValid) return list;
            }

            LandPlotLocation loc = GetPlotLocation(inst, plotId);
            if (loc != null)
            {
                IndexPlotDynamicChildren(key, loc);
                if (_silosByPlot.TryGetValue(key, out list) && list != null && list.Count > 0)
                {
                    return list;
                }
            }

            if (TryRefreshDynamicWithCooldown(inst))
            {
                return _silosByPlot.TryGetValue(key, out list) ? list : null;
            }
            return null;
        }

        public static SlimeFeeder GetFeederForPlot(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (!string.Equals(inst, SessionIdentity.LocalInstanceId, StringComparison.Ordinal)) return null;

            RebuildIfNeeded();
            SceneKey key = new SceneKey(inst, plotId);
            SlimeFeeder feeder;
            if (_feedersByPlot.TryGetValue(key, out feeder) && feeder != null) return feeder;

            LandPlotLocation loc = GetPlotLocation(inst, plotId);
            if (loc != null)
            {
                IndexPlotDynamicChildren(key, loc);
                if (_feedersByPlot.TryGetValue(key, out feeder) && feeder != null)
                {
                    return feeder;
                }
            }

            if (TryRefreshDynamicWithCooldown(inst))
            {
                return _feedersByPlot.TryGetValue(key, out feeder) ? feeder : null;
            }
            return null;
        }

        public static string GetPlotIdForSilo(SiloStorage silo)
        {
            if (silo == null) return null;
            LandPlotLocation loc = silo.GetComponentInParent<LandPlotLocation>();
            if (loc != null && !string.IsNullOrEmpty(loc.id)) return loc.id;

            if (SiloModelField != null && LandPlotGameObjField != null)
            {
                try
                {
                    LandPlotModel lpm = SiloModelField.GetValue(silo) as LandPlotModel;
                    if (lpm != null)
                    {
                        GameObject go = LandPlotGameObjField.GetValue(lpm) as GameObject;
                        if (go != null)
                        {
                            LandPlotLocation loc2 = go.GetComponentInParent<LandPlotLocation>();
                            if (loc2 != null) return loc2.id;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        public static string GetGadgetSiteId(GadgetSite site)
        {
            if (site == null) return null;
            if (GadgetSiteModelField != null)
            {
                try
                {
                    GadgetSiteModel gsm = GadgetSiteModelField.GetValue(site) as GadgetSiteModel;
                    if (gsm != null && !string.IsNullOrEmpty(gsm.id)) return gsm.id;
                }
                catch { }
            }
            IdHandler idh = site.GetComponent<IdHandler>();
            return idh != null ? idh.id : null;
        }
    }
}
