using System;
using System.IO;
using System.Reflection;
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
        public const string PluginVersion = "0.4.1";

        private static bool _resolverRegistered;
        private static Assembly _liteNetLibAsm;

        static Plugin()
        {
            EnsureEmbeddedAssemblies();
        }

        public static void EnsureEmbeddedAssemblies()
        {
            if (!_resolverRegistered)
            {
                _resolverRegistered = true;
                AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;
            }
            if (_liteNetLibAsm == null)
            {
                _liteNetLibAsm = LoadOrFindLiteNetLib();
            }
        }

        private static Assembly LoadOrFindLiteNetLib()
        {
            try
            {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    if (string.Equals(loaded[i].GetName().Name, "LiteNetLib", StringComparison.OrdinalIgnoreCase))
                    {
                        return loaded[i];
                    }
                }

                using (Stream s = typeof(Plugin).Assembly.GetManifestResourceStream("SlimeRancherMP.LiteNetLib.dll"))
                {
                    if (s == null)
                    {
                        UnityEngine.Debug.LogError("[SRMP] Embedded resource SlimeRancherMP.LiteNetLib.dll not found!");
                        return null;
                    }
                    byte[] buf = new byte[s.Length];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int n = s.Read(buf, read, buf.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    Assembly asm = Assembly.Load(buf);
                    UnityEngine.Debug.Log("[SRMP] Preloaded embedded LiteNetLib: " + (asm != null ? asm.FullName : "null"));
                    return asm;
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError("[SRMP] Failed to load embedded LiteNetLib: " + ex);
                return null;
            }
        }

        private static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs args)
        {
            if (args == null || string.IsNullOrEmpty(args.Name)) return null;
            if (!args.Name.StartsWith("LiteNetLib,", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(args.Name, "LiteNetLib", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            if (_liteNetLibAsm != null) return _liteNetLibAsm;
            _liteNetLibAsm = LoadOrFindLiteNetLib();
            return _liteNetLibAsm;
        }

        public static Plugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }

        public ConfigEntry<string> PlayerUuid { get; private set; }
        public ConfigEntry<string> DevClientUuid { get; private set; }
        public ConfigEntry<string> PlayerName { get; private set; }
        public ConfigEntry<string> DefaultIp { get; private set; }
        public ConfigEntry<int> DefaultPort { get; private set; }
        public ConfigEntry<string> TransportMode { get; private set; }
        public ConfigEntry<string> RelayHost { get; private set; }
        public ConfigEntry<int> RelayPort { get; private set; }
        public ConfigEntry<string> CloudSyncUrl { get; private set; }
        public ConfigEntry<bool> CloudSyncDefaultEnabled { get; private set; }
        public ConfigEntry<int> TickRateHz { get; private set; }
        public ConfigEntry<bool> SyncTime { get; private set; }
        public ConfigEntry<bool> SharedMoney { get; private set; }
        public ConfigEntry<bool> SyncPlots { get; private set; }
        public ConfigEntry<bool> SyncActors { get; private set; }
        public ConfigEntry<bool> ShowHud { get; private set; }
        public ConfigEntry<bool> RunInBackground { get; private set; }
        public ConfigEntry<bool> EnableVanillaOptimizations { get; private set; }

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
            EnsureEmbeddedAssemblies();
            Instance = this;
            Log = Logger;

            PlayerUuid = Config.Bind("Player", "PlayerUUID", "", "Identificador persistente unico del jugador (autogenerado).");
            if (string.IsNullOrEmpty(PlayerUuid.Value))
            {
                PlayerUuid.Value = Guid.NewGuid().ToString("N");
                Config.Save();
            }

            DevClientUuid = Config.Bind("Dev", "DevClientUUID", "", "UUID separado para instancias -srmp-client en el mismo PC.");
            ParseCommandLineArgs();

            if (AutoRole == AutoLaunchRole.Client)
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
            DefaultPort = Config.Bind("Network", "DefaultPort", 27015, "Puerto usado para host/cliente.");
            TransportMode = Config.Bind("Network", "TransportMode", "EOS", "Transporte por defecto: EOS (Online gratis cross-platform), STEAM (P2P nativo), UDP (P2P/LAN) o TCP.");
            RelayHost = Config.Bind("Network", "RelayHost", "127.0.0.1", "IP o dominio del servidor de salas online (NAT Punchthrough / Relay).");
            RelayPort = Config.Bind("Network", "RelayPort", 27016, "Puerto UDP del servidor de salas online.");
            CloudSyncUrl = Config.Bind("Cloud", "CloudSyncUrl", "http://127.0.0.1:27017", "URL base opcional del servidor de sincronizacion en la nube (GET /latest/{WorldUUID}, POST /upload/{WorldUUID}).");
            CloudSyncDefaultEnabled = Config.Bind("Cloud", "CloudSyncDefaultEnabled", false, "Activar sincronizacion en la nube por defecto al crear un mundo nuevo.");
            TickRateHz = Config.Bind("Network", "TickRateHz", 20, new ConfigDescription("Frecuencia de envio de posicion del jugador (5-60 Hz).", new AcceptableValueRange<int>(5, 60)));

            SyncTime = Config.Bind("Sync", "SyncTime", true, "Sincronizar la hora del mundo desde el host.");
            SharedMoney = Config.Bind("Sync", "SharedMoney", true, "Compartir Newbucks entre los jugadores.");
            SyncPlots = Config.Bind("Sync", "SyncPlots", true, "Sincronizar construccion y mejoras de parcelas del rancho.");
            SyncActors = Config.Bind("Sync", "SyncActors", true, "Sincronizar slimes, plorts y comida cercanos al jugador.");

            ShowHud = Config.Bind("UI", "ShowHud", true, "Mostrar el HUD compacto de estado multiplayer.");
            RunInBackground = Config.Bind("General", "RunInBackground", true, "Mantener el juego ejecutandose aunque la ventana pierda el foco.");
            EnableVanillaOptimizations = Config.Bind("Performance", "EnableVanillaOptimizations", true, "Aplicar optimizaciones sin cambios de jugabilidad al motor vanilla de Slime Rancher (menos GC y tirones).");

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
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { if (Log != null) Log.LogWarning("[SRMP] Error al desparchear Harmony: " + ex.Message); }
                _harmony = null;
            }

            if (NetworkManager.Instance != null)
            {
                try { NetworkManager.Instance.Shutdown(); }
                catch (Exception ex) { if (Log != null) Log.LogWarning("[SRMP] Error en Shutdown al descargar plugin: " + ex.Message); }
            }

            if (WorldSyncController.Instance != null)
            {
                try { WorldSyncController.Instance.ResetSyncState(); }
                catch (Exception ex) { if (Log != null) Log.LogWarning("[SRMP] Error en ResetSyncState al descargar plugin: " + ex.Message); }
            }

            MultiplayerUI.ResetStaticState();
            SessionAuthority.Reset();
            SceneRegistry.Invalidate();

            if (_resolverRegistered)
            {
                AppDomain.CurrentDomain.AssemblyResolve -= ResolveEmbeddedAssembly;
                _resolverRegistered = false;
            }

            if (_rootObj != null)
            {
                DestroyImmediate(_rootObj);
                _rootObj = null;
            }

            if (Instance == this) Instance = null;
        }
    }
}
