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

        private static readonly Dictionary<string, LandPlotLocation> _plots = new Dictionary<string, LandPlotLocation>();
        private static readonly Dictionary<string, GadgetSite> _gadgetSites = new Dictionary<string, GadgetSite>();
        private static readonly Dictionary<string, AccessDoor> _doors = new Dictionary<string, AccessDoor>();
        private static readonly Dictionary<string, GordoEat> _gordos = new Dictionary<string, GordoEat>();
        private static readonly Dictionary<string, TreasurePod> _pods = new Dictionary<string, TreasurePod>();
        private static readonly Dictionary<string, PuzzleSlot> _puzzleSlots = new Dictionary<string, PuzzleSlot>();
        private static readonly Dictionary<string, Oasis> _oases = new Dictionary<string, Oasis>();
        private static readonly Dictionary<string, WorldStateMasterSwitch> _switches = new Dictionary<string, WorldStateMasterSwitch>();
        private static readonly Dictionary<string, List<SiloStorage>> _silosByPlot = new Dictionary<string, List<SiloStorage>>();
        private static readonly Dictionary<string, SlimeFeeder> _feedersByPlot = new Dictionary<string, SlimeFeeder>();

        private static bool _indexed;
        private static float _lastRebuildTime = -100f;
        private static float _lastDynamicRefreshTime = -100f;
        private const float RebuildCooldownSeconds = 3.0f;
        private const float DynamicRefreshCooldownSeconds = 1.0f;

        private static string MakeKey(string instanceId, string id)
        {
            return SessionIdentity.NormalizeInstanceId(instanceId) + "::" + id;
        }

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
            string inst = SessionIdentity.WorldInstanceId;
            GameModel gm = GetGameModel();

            if (gm != null)
            {
                PopulateFromGameModel(gm, inst);
            }
            else
            {
                PopulateFromSceneScanFallback(inst);
            }

            _lastRebuildTime = Time.realtimeSinceStartup;
            _lastDynamicRefreshTime = _lastRebuildTime;
            _indexed = true;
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
                        string key = MakeKey(inst, kv.Key);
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
                    if (site != null)
                    {
                        _gadgetSites[MakeKey(inst, kv.Key)] = site;
                    }
                }
            }

            Dictionary<string, AccessDoorModel> doors = gm.AllDoors();
            if (doors != null)
            {
                foreach (KeyValuePair<string, AccessDoorModel> kv in doors)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    AccessDoor door = ResolveComponent<AccessDoor>(AccessDoorGameObjField, kv.Value);
                    if (door != null)
                    {
                        _doors[MakeKey(inst, kv.Key)] = door;
                    }
                }
            }

            Dictionary<string, GordoModel> gordos = gm.AllGordos();
            if (gordos != null)
            {
                foreach (KeyValuePair<string, GordoModel> kv in gordos)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    GordoEat gordo = ResolveComponent<GordoEat>(GordoGameObjField, kv.Value);
                    if (gordo != null)
                    {
                        _gordos[MakeKey(inst, kv.Key)] = gordo;
                    }
                }
            }

            Dictionary<string, TreasurePodModel> pods = gm.AllPods();
            if (pods != null)
            {
                foreach (KeyValuePair<string, TreasurePodModel> kv in pods)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    TreasurePod pod = ResolveComponent<TreasurePod>(TreasurePodGameObjField, kv.Value);
                    if (pod != null)
                    {
                        _pods[MakeKey(inst, kv.Key)] = pod;
                    }
                }
            }

            Dictionary<string, PuzzleSlotModel> slots = gm.AllSlots();
            if (slots != null)
            {
                foreach (KeyValuePair<string, PuzzleSlotModel> kv in slots)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    PuzzleSlot slot = ResolveComponent<PuzzleSlot>(PuzzleSlotGameObjField, kv.Value);
                    if (slot != null)
                    {
                        _puzzleSlots[MakeKey(inst, kv.Key)] = slot;
                    }
                }
            }

            Dictionary<string, OasisModel> oases = gm.AllOases();
            if (oases != null)
            {
                foreach (KeyValuePair<string, OasisModel> kv in oases)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    Oasis oasis = ResolveComponent<Oasis>(OasisGameObjField, kv.Value);
                    if (oasis != null)
                    {
                        _oases[MakeKey(inst, kv.Key)] = oasis;
                    }
                }
            }

            Dictionary<string, MasterSwitchModel> switches = gm.AllSwitches();
            if (switches != null)
            {
                foreach (KeyValuePair<string, MasterSwitchModel> kv in switches)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    WorldStateMasterSwitch sw = ResolveComponent<WorldStateMasterSwitch>(SwitchGameObjField, kv.Value);
                    if (sw != null)
                    {
                        _switches[MakeKey(inst, kv.Key)] = sw;
                    }
                }
            }
        }

        private static void PopulateFromSceneScanFallback(string inst)
        {
            LandPlotLocation[] plots = Object.FindObjectsOfType<LandPlotLocation>();
            for (int i = 0; i < plots.Length; i++)
            {
                if (plots[i] != null && !string.IsNullOrEmpty(plots[i].id))
                {
                    string key = MakeKey(inst, plots[i].id);
                    _plots[key] = plots[i];
                    IndexPlotDynamicChildren(key, plots[i]);
                }
            }

            GadgetSite[] sites = Object.FindObjectsOfType<GadgetSite>();
            for (int i = 0; i < sites.Length; i++)
            {
                string sid = GetGadgetSiteId(sites[i]);
                if (!string.IsNullOrEmpty(sid))
                    _gadgetSites[MakeKey(inst, sid)] = sites[i];
            }

            AccessDoor[] doors = Object.FindObjectsOfType<AccessDoor>();
            for (int i = 0; i < doors.Length; i++)
            {
                if (doors[i] != null && !string.IsNullOrEmpty(doors[i].id))
                    _doors[MakeKey(inst, doors[i].id)] = doors[i];
            }

            GordoEat[] gordos = Object.FindObjectsOfType<GordoEat>();
            for (int i = 0; i < gordos.Length; i++)
            {
                if (gordos[i] != null && !string.IsNullOrEmpty(gordos[i].id))
                    _gordos[MakeKey(inst, gordos[i].id)] = gordos[i];
            }

            TreasurePod[] pods = Object.FindObjectsOfType<TreasurePod>();
            for (int i = 0; i < pods.Length; i++)
            {
                if (pods[i] != null && !string.IsNullOrEmpty(pods[i].id))
                    _pods[MakeKey(inst, pods[i].id)] = pods[i];
            }

            PuzzleSlot[] slots = Object.FindObjectsOfType<PuzzleSlot>();
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] != null && !string.IsNullOrEmpty(slots[i].id))
                    _puzzleSlots[MakeKey(inst, slots[i].id)] = slots[i];
            }

            Oasis[] oases = Object.FindObjectsOfType<Oasis>();
            for (int i = 0; i < oases.Length; i++)
            {
                if (oases[i] != null && !string.IsNullOrEmpty(oases[i].id))
                    _oases[MakeKey(inst, oases[i].id)] = oases[i];
            }

            WorldStateMasterSwitch[] switches = Object.FindObjectsOfType<WorldStateMasterSwitch>();
            for (int i = 0; i < switches.Length; i++)
            {
                if (switches[i] != null && !string.IsNullOrEmpty(switches[i].id))
                    _switches[MakeKey(inst, switches[i].id)] = switches[i];
            }
        }

        private static T ResolveComponent<T>(FieldInfo gameObjField, object model) where T : Component
        {
            if (gameObjField == null || model == null) return null;
            GameObject go = gameObjField.GetValue(model) as GameObject;
            if (go == null) return null;
            T comp = go.GetComponent<T>();
            if (comp == null) comp = go.GetComponentInChildren<T>(true);
            return comp;
        }

        private static LandPlotLocation ResolvePlotLocation(LandPlotModel lpm)
        {
            if (LandPlotGameObjField == null || lpm == null) return null;
            GameObject go = LandPlotGameObjField.GetValue(lpm) as GameObject;
            if (go == null) return null;
            LandPlotLocation loc = go.GetComponent<LandPlotLocation>();
            if (loc == null) loc = go.GetComponentInParent<LandPlotLocation>();
            return loc;
        }

        private static GadgetSite ResolveGadgetSite(GadgetSiteModel gsm)
        {
            if (gsm == null) return null;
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
            return null;
        }

        private static void IndexPlotDynamicChildren(string key, LandPlotLocation loc)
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
                if (list.Count > 0)
                {
                    _silosByPlot[key] = list;
                }
                else
                {
                    _silosByPlot.Remove(key);
                }
            }
            else
            {
                _silosByPlot.Remove(key);
            }

            SlimeFeeder feeder = loc.GetComponentInChildren<SlimeFeeder>(true);
            if (feeder != null)
            {
                _feedersByPlot[key] = feeder;
            }
            else
            {
                _feedersByPlot.Remove(key);
            }
        }

        public static void RefreshPlotDynamicChildren(string instanceId)
        {
            _lastDynamicRefreshTime = Time.realtimeSinceStartup;
            _silosByPlot.Clear();
            _feedersByPlot.Clear();
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);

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
                            string key = MakeKey(inst, kv.Key);
                            _plots[key] = loc;
                            IndexPlotDynamicChildren(key, loc);
                        }
                    }
                    return;
                }
            }

            SiloStorage[] silos = Object.FindObjectsOfType<SiloStorage>();
            for (int i = 0; i < silos.Length; i++)
            {
                SiloStorage s = silos[i];
                if (s == null) continue;
                string pid = GetPlotIdForSilo(s);
                if (string.IsNullOrEmpty(pid)) continue;
                string key = MakeKey(inst, pid);
                List<SiloStorage> list;
                if (!_silosByPlot.TryGetValue(key, out list))
                {
                    list = new List<SiloStorage>(2);
                    _silosByPlot[key] = list;
                }
                list.Add(s);
            }

            SlimeFeeder[] feeders = Object.FindObjectsOfType<SlimeFeeder>();
            for (int i = 0; i < feeders.Length; i++)
            {
                SlimeFeeder f = feeders[i];
                if (f == null) continue;
                LandPlotLocation loc = f.GetComponentInParent<LandPlotLocation>();
                if (loc != null && !string.IsNullOrEmpty(loc.id))
                {
                    _feedersByPlot[MakeKey(inst, loc.id)] = f;
                }
            }
        }

        public static LandPlotLocation GetPlotLocation(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, plotId);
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
            RebuildIfNeeded();
            string key = MakeKey(instanceId, siteId);
            GadgetSite site;
            if (_gadgetSites.TryGetValue(key, out site) && site != null) return site;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, GadgetSiteModel> sites = gm.AllGadgetSites();
                GadgetSiteModel gsm;
                if (sites != null && sites.TryGetValue(siteId, out gsm))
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
            if (string.IsNullOrEmpty(doorId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, doorId);
            AccessDoor door;
            if (_doors.TryGetValue(key, out door) && door != null) return door;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, AccessDoorModel> doors = gm.AllDoors();
                AccessDoorModel dm;
                if (doors != null && doors.TryGetValue(doorId, out dm))
                {
                    door = ResolveComponent<AccessDoor>(AccessDoorGameObjField, dm);
                    if (door != null)
                    {
                        _doors[key] = door;
                        return door;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _doors.TryGetValue(key, out door) ? door : null;
            }
            return null;
        }

        public static GordoEat GetGordo(string instanceId, string gordoId)
        {
            if (string.IsNullOrEmpty(gordoId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, gordoId);
            GordoEat g;
            if (_gordos.TryGetValue(key, out g) && g != null) return g;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, GordoModel> gordos = gm.AllGordos();
                GordoModel model;
                if (gordos != null && gordos.TryGetValue(gordoId, out model) && model != null)
                {
                    g = ResolveComponent<GordoEat>(GordoGameObjField, model);
                    if (g != null)
                    {
                        _gordos[key] = g;
                        return g;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _gordos.TryGetValue(key, out g) ? g : null;
            }
            return null;
        }

        public static TreasurePod GetPod(string instanceId, string podId)
        {
            if (string.IsNullOrEmpty(podId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, podId);
            TreasurePod p;
            if (_pods.TryGetValue(key, out p) && p != null) return p;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, TreasurePodModel> pods = gm.AllPods();
                TreasurePodModel pm;
                if (pods != null && pods.TryGetValue(podId, out pm))
                {
                    p = ResolveComponent<TreasurePod>(TreasurePodGameObjField, pm);
                    if (p != null)
                    {
                        _pods[key] = p;
                        return p;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _pods.TryGetValue(key, out p) ? p : null;
            }
            return null;
        }

        public static PuzzleSlot GetPuzzleSlot(string instanceId, string slotId)
        {
            if (string.IsNullOrEmpty(slotId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, slotId);
            PuzzleSlot s;
            if (_puzzleSlots.TryGetValue(key, out s) && s != null) return s;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, PuzzleSlotModel> slots = gm.AllSlots();
                PuzzleSlotModel sm;
                if (slots != null && slots.TryGetValue(slotId, out sm))
                {
                    s = ResolveComponent<PuzzleSlot>(PuzzleSlotGameObjField, sm);
                    if (s != null)
                    {
                        _puzzleSlots[key] = s;
                        return s;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _puzzleSlots.TryGetValue(key, out s) ? s : null;
            }
            return null;
        }

        public static Oasis GetOasis(string instanceId, string oasisId)
        {
            if (string.IsNullOrEmpty(oasisId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, oasisId);
            Oasis o;
            if (_oases.TryGetValue(key, out o) && o != null) return o;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, OasisModel> oases = gm.AllOases();
                OasisModel om;
                if (oases != null && oases.TryGetValue(oasisId, out om))
                {
                    o = ResolveComponent<Oasis>(OasisGameObjField, om);
                    if (o != null)
                    {
                        _oases[key] = o;
                        return o;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _oases.TryGetValue(key, out o) ? o : null;
            }
            return null;
        }

        public static WorldStateMasterSwitch GetSwitch(string instanceId, string switchId)
        {
            if (string.IsNullOrEmpty(switchId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, switchId);
            WorldStateMasterSwitch sw;
            if (_switches.TryGetValue(key, out sw) && sw != null) return sw;

            GameModel gm = GetGameModel();
            if (gm != null)
            {
                Dictionary<string, MasterSwitchModel> switches = gm.AllSwitches();
                MasterSwitchModel sm;
                if (switches != null && switches.TryGetValue(switchId, out sm))
                {
                    sw = ResolveComponent<WorldStateMasterSwitch>(SwitchGameObjField, sm);
                    if (sw != null)
                    {
                        _switches[key] = sw;
                        return sw;
                    }
                }
            }

            if (TryRebuildWithCooldown())
            {
                return _switches.TryGetValue(key, out sw) ? sw : null;
            }
            return null;
        }

        public static List<SiloStorage> GetSilosForPlot(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, plotId);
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

            // O(1) direct plot child refresh (works even if plot is currently hibernated)
            LandPlotLocation loc = GetPlotLocation(instanceId, plotId);
            if (loc != null)
            {
                IndexPlotDynamicChildren(key, loc);
                if (_silosByPlot.TryGetValue(key, out list) && list != null && list.Count > 0)
                {
                    return list;
                }
            }

            if (TryRefreshDynamicWithCooldown(instanceId))
            {
                return _silosByPlot.TryGetValue(key, out list) ? list : null;
            }
            return null;
        }

        public static SlimeFeeder GetFeederForPlot(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, plotId);
            SlimeFeeder feeder;
            if (_feedersByPlot.TryGetValue(key, out feeder) && feeder != null) return feeder;

            // O(1) direct plot child refresh (works even if plot is currently hibernated)
            LandPlotLocation loc = GetPlotLocation(instanceId, plotId);
            if (loc != null)
            {
                IndexPlotDynamicChildren(key, loc);
                if (_feedersByPlot.TryGetValue(key, out feeder) && feeder != null)
                {
                    return feeder;
                }
            }

            if (TryRefreshDynamicWithCooldown(instanceId))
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
            return null;
        }

        public static string GetGadgetSiteId(GadgetSite site)
        {
            if (site == null) return null;
            if (GadgetSiteModelField != null)
            {
                GadgetSiteModel gsm = GadgetSiteModelField.GetValue(site) as GadgetSiteModel;
                if (gsm != null && !string.IsNullOrEmpty(gsm.id)) return gsm.id;
            }
            IdHandler idh = site.GetComponent<IdHandler>();
            return idh != null ? idh.id : null;
        }
    }
}
