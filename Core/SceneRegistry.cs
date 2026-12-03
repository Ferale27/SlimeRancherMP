using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using UnityEngine;

namespace SlimeRancherMP.Core
{
    /// <summary>
    /// Cached lookup registry for scene world objects keyed by (InstanceId, ObjectId)
    /// to avoid expensive FindObjectsOfType scans on network packets and prepare
    /// per-instance isolation for instanced ranches.
    /// </summary>
    public static class SceneRegistry
    {
        private static readonly FieldInfo SiloModelField = AccessTools.Field(typeof(SiloStorage), "model");
        private static readonly FieldInfo LandPlotGameObjField = AccessTools.Field(typeof(LandPlotModel), "gameObj");
        private static readonly FieldInfo GadgetSiteModelField = AccessTools.Field(typeof(GadgetSite), "model");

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

        private static string MakeKey(string instanceId, string id)
        {
            return SessionIdentity.NormalizeInstanceId(instanceId) + "::" + id;
        }

        public static void Invalidate()
        {
            _indexed = false;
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

        public static void RebuildNow()
        {
            Invalidate();
            string inst = SessionIdentity.WorldInstanceId;

            LandPlotLocation[] plots = Object.FindObjectsOfType<LandPlotLocation>();
            for (int i = 0; i < plots.Length; i++)
            {
                if (plots[i] != null && !string.IsNullOrEmpty(plots[i].id))
                    _plots[MakeKey(inst, plots[i].id)] = plots[i];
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

            RefreshPlotDynamicChildren(inst);
            _indexed = true;
        }

        public static void RefreshPlotDynamicChildren(string instanceId)
        {
            _silosByPlot.Clear();
            _feedersByPlot.Clear();
            string inst = SessionIdentity.NormalizeInstanceId(instanceId);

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
            LandPlotLocation loc;
            if (_plots.TryGetValue(MakeKey(instanceId, plotId), out loc) && loc != null) return loc;

            RebuildNow();
            return _plots.TryGetValue(MakeKey(instanceId, plotId), out loc) ? loc : null;
        }

        public static GadgetSite GetGadgetSite(string instanceId, string siteId)
        {
            if (string.IsNullOrEmpty(siteId)) return null;
            RebuildIfNeeded();
            GadgetSite site;
            if (_gadgetSites.TryGetValue(MakeKey(instanceId, siteId), out site) && site != null) return site;

            RebuildNow();
            return _gadgetSites.TryGetValue(MakeKey(instanceId, siteId), out site) ? site : null;
        }

        public static AccessDoor GetDoor(string instanceId, string doorId)
        {
            if (string.IsNullOrEmpty(doorId)) return null;
            RebuildIfNeeded();
            AccessDoor door;
            if (_doors.TryGetValue(MakeKey(instanceId, doorId), out door) && door != null) return door;

            RebuildNow();
            return _doors.TryGetValue(MakeKey(instanceId, doorId), out door) ? door : null;
        }

        public static GordoEat GetGordo(string instanceId, string gordoId)
        {
            if (string.IsNullOrEmpty(gordoId)) return null;
            RebuildIfNeeded();
            GordoEat g;
            if (_gordos.TryGetValue(MakeKey(instanceId, gordoId), out g) && g != null) return g;

            RebuildNow();
            return _gordos.TryGetValue(MakeKey(instanceId, gordoId), out g) ? g : null;
        }

        public static TreasurePod GetPod(string instanceId, string podId)
        {
            if (string.IsNullOrEmpty(podId)) return null;
            RebuildIfNeeded();
            TreasurePod p;
            if (_pods.TryGetValue(MakeKey(instanceId, podId), out p) && p != null) return p;

            RebuildNow();
            return _pods.TryGetValue(MakeKey(instanceId, podId), out p) ? p : null;
        }

        public static PuzzleSlot GetPuzzleSlot(string instanceId, string slotId)
        {
            if (string.IsNullOrEmpty(slotId)) return null;
            RebuildIfNeeded();
            PuzzleSlot s;
            if (_puzzleSlots.TryGetValue(MakeKey(instanceId, slotId), out s) && s != null) return s;

            RebuildNow();
            return _puzzleSlots.TryGetValue(MakeKey(instanceId, slotId), out s) ? s : null;
        }

        public static Oasis GetOasis(string instanceId, string oasisId)
        {
            if (string.IsNullOrEmpty(oasisId)) return null;
            RebuildIfNeeded();
            Oasis o;
            if (_oases.TryGetValue(MakeKey(instanceId, oasisId), out o) && o != null) return o;

            RebuildNow();
            return _oases.TryGetValue(MakeKey(instanceId, oasisId), out o) ? o : null;
        }

        public static WorldStateMasterSwitch GetSwitch(string instanceId, string switchId)
        {
            if (string.IsNullOrEmpty(switchId)) return null;
            RebuildIfNeeded();
            WorldStateMasterSwitch sw;
            if (_switches.TryGetValue(MakeKey(instanceId, switchId), out sw) && sw != null) return sw;

            RebuildNow();
            return _switches.TryGetValue(MakeKey(instanceId, switchId), out sw) ? sw : null;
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

            RefreshPlotDynamicChildren(instanceId);
            return _silosByPlot.TryGetValue(key, out list) ? list : null;
        }

        public static SlimeFeeder GetFeederForPlot(string instanceId, string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            RebuildIfNeeded();
            string key = MakeKey(instanceId, plotId);
            SlimeFeeder feeder;
            if (_feedersByPlot.TryGetValue(key, out feeder) && feeder != null) return feeder;

            RefreshPlotDynamicChildren(instanceId);
            return _feedersByPlot.TryGetValue(key, out feeder) ? feeder : null;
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
