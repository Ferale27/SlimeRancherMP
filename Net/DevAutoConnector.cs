using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    /// <summary>
    /// Automates save loading and Host/Client connection on startup when
    /// launched with -srmp-host or -srmp-client command-line flags.
    /// </summary>
    public sealed class DevAutoConnector : MonoBehaviour
    {
        private bool _menuSeen;
        private bool _hostSaveTriggered;
        private float _worldReadyAt = -1f;
        private float _nextActionTime;
        private int _clientAttempts;
        private bool _clientConnectingStarted;
        private bool _worldWindowPositioned;
        private bool _taskCompleted;
        private int _positionPassesRemaining;
        private float _nextPositionTime;

        private float _hostSaveTriggeredAt = -1f;
        private const float PollInterval = 0.25f;
        private const float ClientRetryInterval = 1.5f;
        private const float HostLoadTimeoutSeconds = 30.0f;
        private const int MaxClientAttempts = 40;

        private void Update()
        {
            Plugin plugin = Plugin.Instance;
            NetworkManager net = NetworkManager.Instance;
            if (plugin == null || net == null) return;

            if (plugin.AutoRole == Plugin.AutoLaunchRole.None)
            {
                Destroy(this);
                return;
            }

            if (GameContext.Instance == null || GameContext.Instance.AutoSaveDirector == null)
            {
                return;
            }

            if (_positionPassesRemaining > 0 && Time.realtimeSinceStartup >= _nextPositionTime)
            {
                _positionPassesRemaining--;
                _nextPositionTime = Time.realtimeSinceStartup + 0.5f;
                ApplyWindowPosition(plugin);
            }

            if (_taskCompleted)
            {
                if (_positionPassesRemaining <= 0)
                {
                    Destroy(this);
                }
                return;
            }

            if (plugin.AutoRole == Plugin.AutoLaunchRole.Host)
            {
                UpdateHost(plugin, net);
            }
            else if (plugin.AutoRole == Plugin.AutoLaunchRole.Client)
            {
                UpdateClient(plugin, net);
            }
        }

        private void UpdateHost(Plugin plugin, NetworkManager net)
        {
            if (!_hostSaveTriggered)
            {
                if (Time.realtimeSinceStartup < _nextActionTime) return;
                _nextActionTime = Time.realtimeSinceStartup + PollInterval;

                if (!Levels.isSpecial())
                {
                    _hostSaveTriggered = true;
                    return;
                }

                AutoSaveDirector asd = GameContext.Instance.AutoSaveDirector;
                if (asd.IsLoadingGame()) return;

                if (!_menuSeen)
                {
                    if (UnityEngine.Object.FindObjectOfType<MainMenuUI>() == null) return;
                    _menuSeen = true;
                    TryPositionWindow(plugin);
                }

                GameData.Summary target = FindHostSave(asd, plugin.CliSaveOverride);
                if (target == null)
                {
                    Plugin.Log.LogWarning("[SRMP Auto] No hay partida guardada para continuar en Host.");
                    Destroy(this);
                    return;
                }

                _hostSaveTriggered = true;
                _hostSaveTriggeredAt = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo(string.Format("[SRMP Auto] Cargando partida '{0}' ({1})...", target.name, target.saveName));
                asd.BeginLoad(target.name, target.saveName, null);
                return;
            }

            if (Levels.isSpecial() || SceneContext.Instance == null || SceneContext.Instance.Player == null)
            {
                _worldReadyAt = -1f;
                if (_hostSaveTriggeredAt > 0f && (Time.realtimeSinceStartup - _hostSaveTriggeredAt) > HostLoadTimeoutSeconds)
                {
                    Plugin.Log.LogWarning("[SRMP Auto] Tiempo agotado esperando carga de partida Host.");
                    Destroy(this);
                }
                return;
            }

            if (_worldReadyAt < 0f)
            {
                _worldReadyAt = Time.realtimeSinceStartup + 0.35f;
                return;
            }

            if (Time.realtimeSinceStartup < _worldReadyAt) return;

            if (!net.IsConnectedOrHosting)
            {
                int port = plugin.EffectivePort;
                Plugin.Log.LogInfo("[SRMP Auto] Iniciando Host automatico en puerto " + port + "...");
                if (!net.StartHost(port))
                {
                    Plugin.Log.LogWarning("[SRMP Auto] No se pudo iniciar Host automatico en puerto " + port + ".");
                }
            }

            if (!_worldWindowPositioned)
            {
                _worldWindowPositioned = true;
                TryPositionWindow(plugin);
            }
            _taskCompleted = true;
        }

        private void UpdateClient(Plugin plugin, NetworkManager net)
        {
            if (!Levels.isSpecial())
            {
                if (net.IsConnectedOrHosting)
                {
                    if (!_worldWindowPositioned)
                    {
                        _worldWindowPositioned = true;
                        TryPositionWindow(plugin);
                    }
                    _taskCompleted = true;
                }
                else if (!_menuSeen)
                {
                    // Hot-reloaded while already inside a world and disconnected: don't poll MainMenuUI forever
                    _taskCompleted = true;
                }
                return;
            }

            if (!_menuSeen)
            {
                if (Time.realtimeSinceStartup < _nextActionTime) return;
                _nextActionTime = Time.realtimeSinceStartup + PollInterval;

                if (UnityEngine.Object.FindObjectOfType<MainMenuUI>() == null) return;
                _menuSeen = true;
                TryPositionWindow(plugin);
                _nextActionTime = Time.realtimeSinceStartup + 1.5f;
                return;
            }

            if (net.IsConnectedOrHosting)
            {
                _clientConnectingStarted = true;
                return;
            }

            if (_clientConnectingStarted && _clientAttempts >= MaxClientAttempts)
            {
                Plugin.Log.LogWarning("[SRMP Auto] Se agoto el tiempo intentando conectar al Host.");
                Destroy(this);
                return;
            }

            if (Time.realtimeSinceStartup < _nextActionTime) return;

            _clientConnectingStarted = true;
            _clientAttempts++;
            _nextActionTime = Time.realtimeSinceStartup + ClientRetryInterval;

            string ip = plugin.EffectiveIp;
            int port = plugin.EffectivePort;
            Plugin.Log.LogInfo(string.Format("[SRMP Auto] Intentando conectar a {0}:{1} (intento {2}/{3})...", ip, port, _clientAttempts, MaxClientAttempts));
            net.Connect(ip, port);
        }

        private static GameData.Summary FindHostSave(AutoSaveDirector asd, string requestedGameName)
        {
            if (!string.IsNullOrEmpty(requestedGameName))
            {
                MethodInfo mi = typeof(AutoSaveDirector).GetMethod(
                    "GetSavesByGameName",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (mi != null)
                {
                    try
                    {
                        List<GameData.Summary> saves = mi.Invoke(asd, new object[] { requestedGameName }) as List<GameData.Summary>;
                        if (saves != null && saves.Count > 0)
                        {
                            return saves[0];
                        }
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning("[SRMP Auto] Error buscando partida '" + requestedGameName + "': " + ex.Message);
                    }
                }
                Plugin.Log.LogWarning("[SRMP Auto] No se encontro la partida '" + requestedGameName + "', usando Continuar.");
            }

            if (asd.HasContinue())
            {
                return asd.GetSaveToContinue();
            }

            return null;
        }

        private void TryPositionWindow(Plugin plugin)
        {
            bool hasPos = plugin.CliWindowX.HasValue && plugin.CliWindowY.HasValue;
            bool hasSize = plugin.CliWindowW.HasValue && plugin.CliWindowH.HasValue;
            if (!hasPos && !hasSize) return;
            _positionPassesRemaining = 3;
            _nextPositionTime = Time.realtimeSinceStartup + 0.5f;
            ApplyWindowPosition(plugin);
        }

        private static void ApplyWindowPosition(Plugin plugin)
        {
            if (plugin.CliWindowW.HasValue && plugin.CliWindowH.HasValue)
            {
                if (Screen.fullScreenMode != FullScreenMode.Windowed ||
                    Screen.width != plugin.CliWindowW.Value ||
                    Screen.height != plugin.CliWindowH.Value)
                {
                    Screen.SetResolution(plugin.CliWindowW.Value, plugin.CliWindowH.Value, FullScreenMode.Windowed);
                }
            }

            if (!plugin.CliWindowX.HasValue || !plugin.CliWindowY.HasValue) return;
            if (Application.platform != RuntimePlatform.WindowsPlayer && Application.platform != RuntimePlatform.WindowsEditor) return;

            try
            {
                int currentPid;
                using (Process proc = Process.GetCurrentProcess())
                {
                    currentPid = proc.Id;
                }
                IntPtr foundHwnd = IntPtr.Zero;
                StringBuilder cls = new StringBuilder(64);
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (pid == (uint)currentPid && IsWindowVisible(hWnd))
                    {
                        cls.Length = 0;
                        GetClassName(hWnd, cls, cls.Capacity);
                        if (cls.ToString() == "UnityWndClass")
                        {
                            foundHwnd = hWnd;
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);

                if (foundHwnd != IntPtr.Zero)
                {
                    const uint SWP_NOSIZE = 0x0001;
                    const uint SWP_NOZORDER = 0x0004;
                    SetWindowPos(foundHwnd, IntPtr.Zero, plugin.CliWindowX.Value, plugin.CliWindowY.Value, 0, 0, SWP_NOSIZE | SWP_NOZORDER);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP Auto] No se pudo posicionar la ventana: " + ex.Message);
            }
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    }
}
