using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SlimeRancherMP.Core;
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
        public const string PluginVersion = "0.3.0";

        public static Plugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }

        public ConfigEntry<string> PlayerUuid { get; private set; }
        public ConfigEntry<string> DevClientUuid { get; private set; }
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

        public enum AutoLaunchRole
        {
            None,
            Host,
            Client
        }

        public AutoLaunchRole AutoRole { get; private set; }
        public string CliNameOverride { get; private set; }
        public string CliIpOverride { get; private set; }
        public int? CliPortOverride { get; private set; }
        public string CliSaveOverride { get; private set; }
        public int? CliWindowX { get; private set; }
        public int? CliWindowY { get; private set; }
        public int? CliWindowW { get; private set; }
        public int? CliWindowH { get; private set; }

        public string EffectivePlayerName
        {
            get { return !string.IsNullOrEmpty(CliNameOverride) ? CliNameOverride : PlayerName.Value; }
        }

        public string EffectiveIp
        {
            get { return !string.IsNullOrEmpty(CliIpOverride) ? CliIpOverride : DefaultIp.Value; }
        }

        public int EffectivePort
        {
            get { return CliPortOverride.HasValue ? CliPortOverride.Value : DefaultPort.Value; }
        }

        private Harmony _harmony;
        private GameObject _rootObj;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            PlayerUuid = Config.Bind("Player", "PlayerUUID", "", "Identificador persistente unico del jugador (autogenerado).");
            if (string.IsNullOrEmpty(PlayerUuid.Value))
            {
                PlayerUuid.Value = Guid.NewGuid().ToString("N");
                Config.Save();
            }

            DevClientUuid = Config.Bind("Dev", "DevClientUUID", "", "UUID separado para instancias -srmp-client en el mismo PC.");
            bool isDevClient = false;
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-srmp-client", StringComparison.OrdinalIgnoreCase))
                {
                    isDevClient = true;
                    break;
                }
            }

            if (isDevClient)
            {
                if (string.IsNullOrEmpty(DevClientUuid.Value) || DevClientUuid.Value == PlayerUuid.Value)
                {
                    DevClientUuid.Value = Guid.NewGuid().ToString("N");
                    Config.Save();
                }
                SessionIdentity.Initialize(DevClientUuid.Value);
            }
            else
            {
                SessionIdentity.Initialize(PlayerUuid.Value);
            }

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

            ParseCommandLineArgs();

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
            if (AutoRole != AutoLaunchRole.None)
            {
                _rootObj.AddComponent<DevAutoConnector>();
            }

            Log.LogInfo(string.Format("{0} v{1} cargado ({2} parches Harmony activos). Pulsa F10 para abrir el menu Multiplayer.", PluginName, PluginVersion, patchedCount));
        }

        private void ParseCommandLineArgs()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "-srmp-host", StringComparison.OrdinalIgnoreCase))
                {
                    AutoRole = AutoLaunchRole.Host;
                }
                else if (string.Equals(arg, "-srmp-client", StringComparison.OrdinalIgnoreCase))
                {
                    AutoRole = AutoLaunchRole.Client;
                }
                else if (string.Equals(arg, "-srmp-ip", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    CliIpOverride = args[++i];
                }
                else if (string.Equals(arg, "-srmp-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int parsedPort;
                    if (int.TryParse(args[++i], out parsedPort) && parsedPort >= 1 && parsedPort <= 65535)
                    {
                        CliPortOverride = parsedPort;
                    }
                }
                else if (string.Equals(arg, "-srmp-name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    CliNameOverride = args[++i];
                }
                else if (string.Equals(arg, "-srmp-save", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    CliSaveOverride = args[++i];
                }
                else if (string.Equals(arg, "-srmp-pos", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string[] parts = args[++i].Split(',');
                    int wx, wy;
                    if (parts.Length == 2 && int.TryParse(parts[0], out wx) && int.TryParse(parts[1], out wy))
                    {
                        CliWindowX = wx;
                        CliWindowY = wy;
                    }
                }
                else if (string.Equals(arg, "-srmp-size", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string[] parts = args[++i].ToLowerInvariant().Split('x');
                    int ww, wh;
                    if (parts.Length == 2 && int.TryParse(parts[0], out ww) && int.TryParse(parts[1], out wh) && ww > 0 && wh > 0)
                    {
                        CliWindowW = ww;
                        CliWindowH = wh;
                    }
                }
            }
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
