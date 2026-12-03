using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SlimeRancherMP.Game;
using SlimeRancherMP.Net;
using SlimeRancherMP.Patches;
using SlimeRancherMP.UI;
using UnityEngine;

namespace SlimeRancherMP
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.ferale.slimeranchermp";
        public const string PluginName = "SlimeRancherMP";
        public const string PluginVersion = "0.2.0";

        public static Plugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }

        public ConfigEntry<string> PlayerName { get; private set; }
        public ConfigEntry<string> DefaultIp { get; private set; }
        public ConfigEntry<int> DefaultPort { get; private set; }
        public ConfigEntry<int> TickRateHz { get; private set; }
        public ConfigEntry<bool> SyncTime { get; private set; }
        public ConfigEntry<bool> SharedMoney { get; private set; }
        public ConfigEntry<bool> SyncPlots { get; private set; }
        public ConfigEntry<bool> SyncActors { get; private set; }
        public ConfigEntry<bool> ShowHud { get; private set; }
        public ConfigEntry<bool> RunInBackground { get; private set; }

        private Harmony _harmony;
        private GameObject _rootObj;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            PlayerName = Config.Bind("Player", "PlayerName", "Beatrix", "Nombre visible para otros jugadores.");
            DefaultIp = Config.Bind("Network", "DefaultIp", "127.0.0.1", "IP por defecto al conectar como cliente.");
            DefaultPort = Config.Bind("Network", "DefaultPort", 27015, "Puerto TCP usado para host/cliente.");
            TickRateHz = Config.Bind("Network", "TickRateHz", 20, "Frecuencia de envio de posicion del jugador (5-60 Hz).");

            SyncTime = Config.Bind("Sync", "SyncTime", true, "Sincronizar la hora del mundo desde el host.");
            SharedMoney = Config.Bind("Sync", "SharedMoney", true, "Compartir Newbucks entre los jugadores.");
            SyncPlots = Config.Bind("Sync", "SyncPlots", true, "Sincronizar construccion y mejoras de parcelas del rancho.");
            SyncActors = Config.Bind("Sync", "SyncActors", true, "Sincronizar slimes, plorts y comida cercanos al jugador.");

            ShowHud = Config.Bind("UI", "ShowHud", true, "Mostrar el HUD compacto de estado multiplayer.");
            RunInBackground = Config.Bind("General", "RunInBackground", true, "Mantener el juego ejecutandose aunque la ventana pierda el foco.");

            if (RunInBackground.Value)
            {
                Application.runInBackground = true;
            }

            _harmony = new Harmony(PluginGuid);
            int patchedCount = GamePatches.ApplyAll(_harmony);

            _rootObj = new GameObject("SlimeRancherMP_Root");
            _rootObj.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(_rootObj);

            _rootObj.AddComponent<NetworkManager>();
            _rootObj.AddComponent<WorldSyncController>();
            _rootObj.AddComponent<MultiplayerUI>();

            Log.LogInfo(string.Format("{0} v{1} cargado ({2} parches Harmony activos). Pulsa F10 para abrir el menu Multiplayer.", PluginName, PluginVersion, patchedCount));
        }

        private void OnDestroy()
        {
            if (_harmony != null)
            {
                _harmony.UnpatchSelf();
            }
            if (_rootObj != null)
            {
                Destroy(_rootObj);
            }
        }
    }
}
