using System;
using System.Collections.Generic;
using SlimeRancherMP.Core;
using SlimeRancherMP.Game;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.UI
{
    public sealed class MultiplayerUI : MonoBehaviour
    {
        public static bool ShouldCaptureInput { get; private set; }

        public static void ResetStaticState()
        {
            ShouldCaptureInput = false;
        }

        private bool _showMenu = false;
        private bool _showQaTools = false;
        private bool _chatFocused = false;
        private bool _eatNextQuickChatY = false;
        private float _configSaveDueAt = -1f;
        private readonly List<Action> _deferredUiActions = new List<Action>(4);
        private Rect _windowRect = new Rect(30, 60, 470, 690);
        private Rect _qaWindowRect = new Rect(515, 60, 300, 340);
        private Vector2 _chatScroll;
        private Vector2 _playersScroll;

        private string _ipInput = "127.0.0.1";
        private string _portInput = "27015";
        private string _relayHostInput = "127.0.0.1";
        private string _relayPortInput = "27016";
        private string _cloudUrlInput = "http://127.0.0.1:27017";
        private string _roomCodeInput = "";
        private string _eosCodeInput = "";
        private string _steamCodeInput = "";
        private string _p2pHostCodeInput = "";
        private string _p2pPunchCodeInput = "";
        private bool _steamFriendsOnly = false;
        private int _connTab = 0; // 0 = Online (EOS Gratis), 1 = Steam, 2 = P2P Directo, 3 = Avanzado (Relay/TCP)
        private string _nameInput = "Beatrix";
        private string _chatInput = "";
        private bool _initializedInputs = false;
        private P2PEndpointBundle _localAdapterSnapshot;
        private static readonly string[] ConnTabLabels = new string[] { "Online", "Steam", "P2P Directo", "Avanzado" };

        private void OnDestroy()
        {
            FlushDebouncedConfigSave(true);
            _showMenu = false;
            _chatFocused = false;
            ShouldCaptureInput = false;
        }

        private void ScheduleConfigSave()
        {
            _configSaveDueAt = Time.realtimeSinceStartup + 0.5f;
        }

        private void FlushDebouncedConfigSave(bool force)
        {
            if (_configSaveDueAt < 0f) return;
            if (!force && Time.realtimeSinceStartup < _configSaveDueAt) return;
            _configSaveDueAt = -1f;
            if (Plugin.Instance != null)
            {
                Plugin.Instance.Config.Save();
            }
        }

        private static bool IsGamePausedOrMenuOpen()
        {
            if (Levels.isSpecial()) return true;
            if (SceneContext.Instance != null && SceneContext.Instance.TimeDirector != null && SceneContext.Instance.TimeDirector.HasPauser())
            {
                return true;
            }
            return false;
        }

        private void DeferUiAction(Action act)
        {
            if (act != null) _deferredUiActions.Add(act);
        }

        private static Rect ClampRectToScreen(Rect r)
        {
            float maxW = Math.Max(200f, Screen.width - 20f);
            float maxH = Math.Max(200f, Screen.height - 20f);
            if (r.width > maxW) r.width = maxW;
            if (r.height > maxH) r.height = maxH;
            if (r.x < 0f) r.x = 0f;
            if (r.y < 0f) r.y = 0f;
            if (r.x + r.width > Screen.width) r.x = Math.Max(0f, Screen.width - r.width);
            if (r.y + r.height > Screen.height) r.y = Math.Max(0f, Screen.height - r.height);
            return r;
        }

        private void Update()
        {
            FlushDebouncedConfigSave(false);

            if (Plugin.Instance != null && Plugin.Instance.RunInBackground.Value && !Application.runInBackground)
            {
                Application.runInBackground = true;
            }

            if (!_initializedInputs && Plugin.Instance != null)
            {
                _ipInput = Plugin.Instance.EffectiveIp;
                _portInput = Plugin.Instance.EffectivePort.ToString();
                _relayHostInput = Plugin.Instance.RelayHost.Value;
                _relayPortInput = Plugin.Instance.RelayPort.Value.ToString();
                _cloudUrlInput = Plugin.Instance.CloudSyncUrl.Value;
                if (string.Equals(Plugin.Instance.TransportMode.Value, "TCP", StringComparison.OrdinalIgnoreCase))
                {
                    _connTab = 3;
                }
                else if (string.Equals(Plugin.Instance.TransportMode.Value, "UDP", StringComparison.OrdinalIgnoreCase))
                {
                    _connTab = 2;
                }
                else if (string.Equals(Plugin.Instance.TransportMode.Value, "STEAM", StringComparison.OrdinalIgnoreCase))
                {
                    _connTab = SteamTransport.IsSteamAvailable() ? 1 : 0;
                }
                else
                {
                    _connTab = EosTransport.IsAvailable() ? 0 : (SteamTransport.IsSteamAvailable() ? 1 : 2);
                }
                _localAdapterSnapshot = new P2PEndpointBundle();
                NatTraversalHelper.DetectLocalAdapters(_localAdapterSnapshot);
                _nameInput = Plugin.Instance.EffectivePlayerName;
                _initializedInputs = true;
            }

            if (Input.GetKeyDown(KeyCode.F10))
            {
                _showMenu = !_showMenu;
                if (!_showMenu)
                {
                    _chatFocused = false;
                }
                UpdateCursorState();
            }

            if (!_showMenu && !_chatFocused && Input.GetKeyDown(KeyCode.Y) && !IsGamePausedOrMenuOpen())
            {
                _chatFocused = true;
                _eatNextQuickChatY = true;
                UpdateCursorState();
            }

            if (_chatFocused && Input.GetKeyDown(KeyCode.Escape))
            {
                _chatFocused = false;
                _eatNextQuickChatY = false;
                _chatInput = "";
                UpdateCursorState();
            }

            ShouldCaptureInput = _showMenu || _chatFocused;
        }

        private void UpdateCursorState()
        {
            if (_showMenu || _chatFocused)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
            else if (!IsGamePausedOrMenuOpen())
            {
                Cursor.visible = false;
                Cursor.lockState = CursorLockMode.Locked;
            }
        }

        private void OnGUI()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            if (Plugin.Instance != null && Plugin.Instance.ShowHud.Value)
            {
                DrawCornerHud(net);
                DrawChatOverlay(net);
            }

            if (_chatFocused && !_showMenu)
            {
                DrawQuickChatBar(net);
            }

            if (_showMenu)
            {
                _windowRect = ClampRectToScreen(_windowRect);
                _windowRect = GUI.Window(94120, _windowRect, DrawMenuWindow, "SlimeRancherMP v" + Plugin.PluginVersion + "  [F10 Cerrar]");
                if (_showQaTools)
                {
                    _qaWindowRect = ClampRectToScreen(_qaWindowRect);
                    _qaWindowRect = GUI.Window(94121, _qaWindowRect, DrawQaWindow, "Herramientas QA (Pruebas)");
                }
            }

            if (_deferredUiActions.Count > 0)
            {
                for (int i = 0; i < _deferredUiActions.Count; i++)
                {
                    try { _deferredUiActions[i](); }
                    catch (Exception ex) { if (Plugin.Log != null) Plugin.Log.LogWarning("[SRMP] Error en accion UI: " + ex.Message); }
                }
                _deferredUiActions.Clear();
            }
        }

        private void DrawCornerHud(NetworkManager net)
        {
            string stateText;
            if (net.Role == NetworkRole.Host)
            {
                string roomPart = !string.IsNullOrEmpty(net.ActiveRoomCode) ? (" | Sala: " + net.ActiveRoomCode) : "";
                stateText = string.Format("<b>HOST</b>{0} | Jugadores: {1} | [F10] Menu", roomPart, net.PlayerCount);
            }
            else if (net.Role == NetworkRole.Client)
            {
                stateText = string.Format("<b>CLIENTE</b> ({0}) | Jugadores: {1} | {2} ms | [F10]", net.TransportSummary, net.PlayerCount, net.CurrentPingMs);
            }
            else
            {
                stateText = "SlimeRancherMP | Offline | <b>[F10]</b> Multiplayer";
            }

            float x = Screen.width - 375f;
            GUI.Box(new Rect(x, 10f, 365f, 30f), "");
            GUI.Label(new Rect(x + 10f, 15f, 345f, 22f), stateText);
        }

        private void DrawChatOverlay(NetworkManager net)
        {
            List<ChatEntry> log = net.ChatLog;
            if (log.Count == 0) return;

            float now = Time.realtimeSinceStartup;
            float baseY = Screen.height - 190f;
            int shown = 0;

            for (int i = Math.Max(0, log.Count - 6); i < log.Count; i++)
            {
                ChatEntry entry = log[i];
                if (!_showMenu && !_chatFocused && (now - entry.Timestamp) > 9.0f) continue;

                float y = baseY + shown * 20f;
                string line = entry.IsSystem
                    ? string.Format("<color=#FFD166>[*] {0}</color>", entry.Text)
                    : string.Format("<b>{0}:</b> {1}", entry.Sender, entry.Text);
                GUI.Label(new Rect(16f, y, 520f, 22f), line);
                shown++;
            }
        }

        private void DrawQuickChatBar(NetworkManager net)
        {
            Event e = Event.current;
            if (_eatNextQuickChatY && e.type == EventType.KeyDown && (e.keyCode == KeyCode.Y || e.character == 'y' || e.character == 'Y'))
            {
                _eatNextQuickChatY = false;
                e.Use();
            }
            if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter))
            {
                net.SendChat(_chatInput);
                _chatInput = "";
                _chatFocused = false;
                _eatNextQuickChatY = false;
                UpdateCursorState();
                e.Use();
                return;
            }

            GUI.Box(new Rect(14f, Screen.height - 52f, 430f, 36f), "");
            GUI.SetNextControlName("SRMP_QuickChat");
            _chatInput = GUI.TextField(new Rect(20f, Screen.height - 46f, 345f, 24f), _chatInput, 180);
            GUI.FocusControl("SRMP_QuickChat");

            if (GUI.Button(new Rect(372f, Screen.height - 46f, 65f, 24f), "Enviar"))
            {
                net.SendChat(_chatInput);
                _chatInput = "";
                _chatFocused = false;
                UpdateCursorState();
            }
        }

        private void DrawMenuWindow(int id)
        {
            NetworkManager net = NetworkManager.Instance;
            Plugin cfg = Plugin.Instance;

            GUILayout.Label("Estado: <b>" + net.StatusMessage + "</b>");
            if (SessionAuthority.IsSessionActive)
            {
                string authTag = SessionAuthority.IsLocalAuthority ? "TU (Autoridad)" : SessionAuthority.ShortAuthorityId;
                int saveVer = SessionIdentity.CurrentWorld != null ? SessionIdentity.CurrentWorld.SaveVersion : 0;
                GUILayout.Label(string.Format("Mundo: <b>{0}</b> (v{1}) | Instancia: <b>{2}</b> | Autoridad: <b>{3}</b>",
                    SessionIdentity.CurrentWorld != null ? SessionIdentity.CurrentWorld.ShortWorldId : "--------",
                    saveVer,
                    SessionIdentity.LocalInstanceId,
                    authTag));
            }
            else
            {
                GUILayout.Label("PlayerUUID: <b>" + SessionIdentity.ShortPlayerId + "</b>");
            }
            GUILayout.Space(6);

            // Profile
            GUILayout.BeginHorizontal();
            GUILayout.Label("Nombre:", GUILayout.Width(70));
            string newName = GUILayout.TextField(_nameInput, 24);
            if (newName != _nameInput)
            {
                _nameInput = newName;
                if (cfg != null && string.IsNullOrEmpty(cfg.CliNameOverride))
                {
                    cfg.PlayerName.Value = _nameInput;
                    ScheduleConfigSave();
                }
            }
            GUILayout.EndHorizontal();

            // Connection mode tabs
            GUI.enabled = !net.IsConnectedOrHosting;
            _connTab = GUILayout.Toolbar(_connTab, ConnTabLabels);
            GUI.enabled = true;
            GUILayout.Space(4);

            int port;
            if (!int.TryParse(_portInput, out port) || port < 1 || port > 65535)
            {
                port = 27015;
            }

            int relayPort;
            if (!int.TryParse(_relayPortInput, out relayPort) || relayPort < 1 || relayPort > 65535)
            {
                relayPort = 27016;
            }

            if (_connTab == 0)
            {
                // EOS Anonymous DeviceID Lobby + P2P Relay (0 EUR, 0 accounts, 0 VPN, 100% CGNAT, cross-store)
                bool eosReady = EosTransport.IsAvailable();
                if (eosReady)
                {
                    GUILayout.Label("<color=#7CFFB2><b>Online Directo (Gratis)</b></color> — sin cuentas, sin VPN, salta CGNAT y funciona en Steam/Epic/GOG.");
                }
                else
                {
                    GUILayout.Label("<color=#FF8888>EOSSDK-Win64-Shipping.dll no encontrado.</color> " + EosTransport.UnavailableReason);
                }

                if (net.IsEosSession && !string.IsNullOrEmpty(net.ActiveRoomCode))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("<b>Codigo de Sala:</b>", GUILayout.Width(108));
                    GUILayout.TextField(net.ActiveRoomCode, 12);
                    if (GUILayout.Button("Copiar", GUILayout.Width(64)))
                    {
                        GUIUtility.systemCopyBuffer = net.ActiveRoomCode;
                        net.AddSystemChat("Codigo de sala " + net.ActiveRoomCode + " copiado al portapapeles.");
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.BeginHorizontal();
                GUILayout.Label("Codigo:", GUILayout.Width(52));
                _eosCodeInput = GUILayout.TextField(_eosCodeInput, 12, GUILayout.Width(120)).ToUpperInvariant();
                GUI.enabled = eosReady && !net.IsConnectedOrHosting;
                if (GUILayout.Button("Crear Sala", GUILayout.Height(28)))
                {
                    DeferUiAction(delegate () { SaveEosDefault(); net.StartEosHost(); });
                }
                if (GUILayout.Button("Unirse", GUILayout.Height(28)))
                {
                    string code = _eosCodeInput;
                    DeferUiAction(delegate () { SaveEosDefault(); net.ConnectEosRoom(code); });
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                GUILayout.Label("<i>Host: pulsa Crear Sala y pasa el codigo de 6 letras. Amigo: pegalo y pulsa Unirse.</i>");
            }
            else if (_connTab == 1)
            {
                // Native Steamworks P2P + Steam Lobby mode (Slime Rancher AppID 433340, zero port forwarding)
                bool steamReady = SteamTransport.IsSteamAvailable();
                if (steamReady)
                {
                    string steamUser = SteamTransport.GetLocalSteamName();
                    GUILayout.Label("Steam listo: <b>" + (string.IsNullOrEmpty(steamUser) ? "Conectado" : steamUser) + "</b> (invitaciones de amigos sin abrir puertos)");
                }
                else
                {
                    GUILayout.Label("<color=#FF8888>Steam no detectado.</color> Usa la pestana <b>Online</b> o <b>P2P Directo</b>.");
                }

                GUI.enabled = steamReady && !net.IsConnectedOrHosting;
                _steamFriendsOnly = GUILayout.Toggle(_steamFriendsOnly, " Solo amigos de Steam (desmarca para permitir codigo)");
                GUI.enabled = true;

                if (net.IsSteamSession && !string.IsNullOrEmpty(net.ActiveRoomCode))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("<b>Codigo Steam:</b>", GUILayout.Width(100));
                    GUILayout.TextField(net.ActiveRoomCode, 24);
                    if (GUILayout.Button("Copiar", GUILayout.Width(64)))
                    {
                        GUIUtility.systemCopyBuffer = net.ActiveRoomCode;
                        net.AddSystemChat("Codigo Steam copiado al portapapeles.");
                    }
                    GUILayout.EndHorizontal();

                    if (net.CanOpenSteamInviteOverlay)
                    {
                        if (GUILayout.Button("Invitar Amigos de Steam (Shift+Tab)", GUILayout.Height(24)))
                        {
                            net.OpenSteamInviteOverlay();
                        }
                    }
                }

                GUILayout.BeginHorizontal();
                GUILayout.Label("Codigo:", GUILayout.Width(52));
                _steamCodeInput = GUILayout.TextField(_steamCodeInput, 24, GUILayout.Width(130)).ToUpperInvariant();
                GUI.enabled = steamReady && !net.IsConnectedOrHosting;
                if (GUILayout.Button("Crear en Steam", GUILayout.Height(26)))
                {
                    bool friendsOnly = _steamFriendsOnly;
                    DeferUiAction(delegate () { SaveSteamDefault(); net.StartSteamHost(friendsOnly); });
                }
                if (GUILayout.Button("Unirse", GUILayout.Height(26)))
                {
                    string code = _steamCodeInput;
                    DeferUiAction(delegate () { SaveSteamDefault(); net.ConnectSteamLobbyCode(code); });
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                GUILayout.Label("<i>Tip: tus amigos tambien pueden hacer clic derecho en Steam -> Unirse a partida.</i>");
            }
            else if (_connTab == 2)
            {
                // Serverless P2P (STUN Hole Punching + IPv6 + UPnP) + Direct IP / Free Mesh VPN (Radmin/Tailscale/ZeroTier)
                GUILayout.Label("<b>P2P Sin Servidor</b> (IPv6 / UPnP / STUN Hole Punching)");

                if (_localAdapterSnapshot != null)
                {
                    if (!string.IsNullOrEmpty(_localAdapterSnapshot.VpnIPv4))
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("<color=#7CFFB2>" + _localAdapterSnapshot.VpnName + ":</color> <b>" + _localAdapterSnapshot.VpnIPv4 + "</b>");
                        if (GUILayout.Button("Copiar IP", GUILayout.Width(76)))
                        {
                            GUIUtility.systemCopyBuffer = _localAdapterSnapshot.VpnIPv4;
                            net.AddSystemChat("IP de " + _localAdapterSnapshot.VpnName + " copiada.");
                        }
                        if (!net.IsConnectedOrHosting && GUILayout.Button("Usar", GUILayout.Width(52)))
                        {
                            _ipInput = _localAdapterSnapshot.VpnIPv4;
                        }
                        GUILayout.EndHorizontal();
                    }
                    else if (!string.IsNullOrEmpty(_localAdapterSnapshot.GlobalIPv6))
                    {
                        GUILayout.Label("<color=#7CFFB2>IPv6 global detectada</color> (salta CGNAT directo)");
                    }
                }

                if (net.IsServerlessP2PSession)
                {
                    if (!string.IsNullOrEmpty(net.LocalP2PDiagnosis))
                    {
                        GUILayout.Label("<i>Red: " + net.LocalP2PDiagnosis + "</i>");
                    }
                    if (!string.IsNullOrEmpty(net.LocalP2PCode))
                    {
                        string codeLabel = net.Role == NetworkRole.Host ? "<b>Tu Codigo Host:</b>" : "<b>Tu Respuesta:</b>";
                        GUILayout.BeginHorizontal();
                        GUILayout.Label(codeLabel, GUILayout.Width(106));
                        GUILayout.TextField(net.LocalP2PCode, 96);
                        if (GUILayout.Button("Copiar", GUILayout.Width(60)))
                        {
                            GUIUtility.systemCopyBuffer = net.LocalP2PCode;
                            net.AddSystemChat("Codigo P2P copiado al portapapeles.");
                        }
                        GUILayout.EndHorizontal();
                    }
                    if (net.Role == NetworkRole.Host)
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("Resp. Cliente:", GUILayout.Width(90));
                        _p2pPunchCodeInput = GUILayout.TextField(_p2pPunchCodeInput, 96);
                        if (GUILayout.Button("Punch", GUILayout.Width(60)))
                        {
                            net.AddServerlessClientPunchCode(_p2pPunchCodeInput);
                        }
                        GUILayout.EndHorizontal();
                    }
                }

                GUILayout.BeginHorizontal();
                GUILayout.Label("Codigo:", GUILayout.Width(52));
                _p2pHostCodeInput = GUILayout.TextField(_p2pHostCodeInput, 96, GUILayout.Width(155));
                GUI.enabled = !net.IsConnectedOrHosting;
                if (GUILayout.Button("Crear Host P2P", GUILayout.Height(25)))
                {
                    int p = port;
                    DeferUiAction(delegate () { SaveConnDefaults(p, false); net.StartServerlessP2PHost(p); });
                }
                if (GUILayout.Button("Unirse P2P", GUILayout.Height(25)))
                {
                    int p = port;
                    string hc = _p2pHostCodeInput;
                    DeferUiAction(delegate () { SaveConnDefaults(p, false); net.ConnectServerlessP2P(hc); });
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();

                GUILayout.Space(4);
                GUILayout.Label("<b>IP Directa / LAN / VPN</b> (Radmin VPN, Tailscale, IPv6)");
                GUILayout.BeginHorizontal();
                GUILayout.Label("IP:", GUILayout.Width(24));
                _ipInput = GUILayout.TextField(_ipInput, 64, GUILayout.Width(175));
                GUILayout.Label("Puerto:", GUILayout.Width(48));
                _portInput = GUILayout.TextField(_portInput, 6, GUILayout.Width(58));
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUI.enabled = !net.IsConnectedOrHosting;
                if (GUILayout.Button("Crear Host IP", GUILayout.Height(24)))
                {
                    int p = port;
                    DeferUiAction(delegate () { SaveConnDefaults(p, false); net.SetPreferredBackend(TransportBackend.UdpLiteNetLib); net.StartHost(p); });
                }
                if (GUILayout.Button("Unirse por IP", GUILayout.Height(24)))
                {
                    int p = port;
                    string ip = _ipInput.Trim();
                    DeferUiAction(delegate () { SaveConnDefaults(p, false); net.SetPreferredBackend(TransportBackend.UdpLiteNetLib); net.Connect(ip, p); });
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
            else
            {
                // Advanced: Self-hosted RelayServer + TCP LAN
                GUILayout.Label("<b>Relay propio (opcional)</b>");
                GUILayout.BeginHorizontal();
                GUILayout.Label("Relay:", GUILayout.Width(42));
                _relayHostInput = GUILayout.TextField(_relayHostInput, 64, GUILayout.Width(175));
                GUILayout.Label(":", GUILayout.Width(10));
                _relayPortInput = GUILayout.TextField(_relayPortInput, 6, GUILayout.Width(60));
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("Codigo:", GUILayout.Width(52));
                _roomCodeInput = GUILayout.TextField(_roomCodeInput, 12, GUILayout.Width(110)).ToUpperInvariant();
                GUI.enabled = !net.IsConnectedOrHosting;
                if (GUILayout.Button("Crear Sala", GUILayout.Height(24)))
                {
                    int rp = relayPort;
                    string rh = _relayHostInput.Trim();
                    DeferUiAction(delegate () { SaveRelayDefaults(rp); net.StartOnlineHost(rh, rp); });
                }
                if (GUILayout.Button("Unirse", GUILayout.Height(24)))
                {
                    int rp = relayPort;
                    string rh = _relayHostInput.Trim();
                    string rc = _roomCodeInput;
                    DeferUiAction(delegate () { SaveRelayDefaults(rp); net.ConnectOnlineRoom(rh, rp, rc); });
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();

                GUILayout.Space(6);
                GUILayout.Label("<b>TCP LAN (respaldo clasico)</b>");
                GUILayout.BeginHorizontal();
                GUILayout.Label("IP:", GUILayout.Width(25));
                _ipInput = GUILayout.TextField(_ipInput, 48, GUILayout.Width(165));
                GUILayout.Label("Puerto:", GUILayout.Width(50));
                _portInput = GUILayout.TextField(_portInput, 6, GUILayout.Width(70));
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUI.enabled = !net.IsConnectedOrHosting;
                if (GUILayout.Button("Crear Host TCP", GUILayout.Height(24)))
                {
                    int p = port;
                    DeferUiAction(delegate () { SaveConnDefaults(p, true); net.SetPreferredBackend(TransportBackend.TcpLan); net.StartHost(p); });
                }
                if (GUILayout.Button("Unirse TCP", GUILayout.Height(24)))
                {
                    int p = port;
                    string ip = _ipInput.Trim();
                    DeferUiAction(delegate () { SaveConnDefaults(p, true); net.SetPreferredBackend(TransportBackend.TcpLan); net.Connect(ip, p); });
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUI.enabled = net.IsConnectedOrHosting;
            if (GUILayout.Button("Desconectar", GUILayout.Height(24)))
            {
                DeferUiAction(delegate () { net.Shutdown(); });
            }
            if (net.Role == NetworkRole.Host && net.PlayerCount > 1)
            {
                if (GUILayout.Button("Ceder Host (Migrar)", GUILayout.Height(24)))
                {
                    DeferUiAction(delegate () { net.RequestTransferHost(); });
                }
            }
            if (net.Role == NetworkRole.Client)
            {
                if (GUILayout.Button("Reconectar", GUILayout.Height(24)))
                {
                    DeferUiAction(delegate () { net.Reconnect(); });
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            // Optional Cloud Sync controls
            if (cfg != null)
            {
                GUILayout.Space(4);
                bool cloudToggleVal = SessionAuthority.IsSessionActive && SessionIdentity.CurrentWorld != null
                    ? SessionIdentity.CurrentWorld.CloudSyncEnabled
                    : cfg.CloudSyncDefaultEnabled.Value;
                bool newCloudToggle = GUILayout.Toggle(cloudToggleVal, " Sincronizacion en la Nube (opcional)");
                if (newCloudToggle != cloudToggleVal)
                {
                    bool toggled = newCloudToggle;
                    DeferUiAction(delegate ()
                    {
                        cfg.CloudSyncDefaultEnabled.Value = toggled;
                        ScheduleConfigSave();
                        if (SessionAuthority.IsLocalAuthority && SessionIdentity.CurrentWorld != null)
                        {
                            SessionIdentity.CurrentWorld.CloudSyncEnabled = toggled;
                            if (WorldSyncController.Instance != null) WorldSyncController.Instance.SaveHostSidecarNow();
                        }
                    });
                }
                if (cloudToggleVal)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Nube:", GUILayout.Width(42));
                    string newCloudUrl = GUILayout.TextField(_cloudUrlInput, 128);
                    if (newCloudUrl != _cloudUrlInput)
                    {
                        _cloudUrlInput = newCloudUrl;
                        cfg.CloudSyncUrl.Value = _cloudUrlInput.Trim();
                        ScheduleConfigSave();
                    }
                    GUILayout.EndHorizontal();

                    GUILayout.BeginHorizontal();
                    GUI.enabled = !CloudSyncClient.IsBusy && SessionAuthority.IsLocalAuthority && WorldSyncController.IsInWorld();
                    if (GUILayout.Button("Subir a Nube", GUILayout.Height(22)))
                    {
                        if (WorldSyncController.Instance != null) WorldSyncController.Instance.TriggerManualCloudUpload();
                    }
                    GUI.enabled = !CloudSyncClient.IsBusy && SessionIdentity.CurrentWorld != null && !string.IsNullOrEmpty(SessionIdentity.CurrentWorld.WorldUUID);
                    if (GUILayout.Button("Descargar Nube", GUILayout.Height(22)))
                    {
                        if (WorldSyncController.Instance != null) WorldSyncController.Instance.TriggerManualCloudDownload();
                    }
                    GUI.enabled = true;
                    GUILayout.EndHorizontal();
                    GUILayout.Label("<i>Nube: " + CloudSyncClient.LastStatus + "</i>");
                }
            }

            if (GUILayout.Button(_showQaTools ? "Ocultar Herramientas QA" : "Mostrar Herramientas QA (Pruebas)", GUILayout.Height(24)))
            {
                _showQaTools = !_showQaTools;
            }

            // Sync options
            if (cfg != null)
            {
                GUILayout.Space(8);
                GUILayout.Label("<b>Opciones de Sincronizacion</b>");

                bool syncChanged = false;
                bool tTime = GUILayout.Toggle(cfg.SyncTime.Value, " Sincronizar hora del dia (Host)");
                if (tTime != cfg.SyncTime.Value) { cfg.SyncTime.Value = tTime; syncChanged = true; }

                bool tMoney = GUILayout.Toggle(cfg.SharedMoney.Value, " Newbucks compartidos");
                if (tMoney != cfg.SharedMoney.Value) { cfg.SharedMoney.Value = tMoney; syncChanged = true; }

                bool tPlots = GUILayout.Toggle(cfg.SyncPlots.Value, " Sincronizar parcelas / corrales del rancho");
                if (tPlots != cfg.SyncPlots.Value) { cfg.SyncPlots.Value = tPlots; syncChanged = true; }

                bool tActors = GUILayout.Toggle(cfg.SyncActors.Value, " Sincronizar slimes, plorts y comida cercanos");
                if (tActors != cfg.SyncActors.Value) { cfg.SyncActors.Value = tActors; syncChanged = true; }

                if (syncChanged) cfg.Config.Save();
            }

            // Players list
            GUILayout.Space(8);
            GUILayout.Label("<b>Jugadores en sesion (" + net.PlayerCount + ")</b>");
            _playersScroll = GUILayout.BeginScrollView(_playersScroll, GUILayout.Height(105));
            if (!net.IsConnectedOrHosting)
            {
                GUILayout.Label("<i>No conectado.</i>");
            }
            else
            {
                GUILayout.Label(string.Format("• [#{0}] {1} (Tu)", net.LocalPlayerId, _nameInput));
                foreach (RemotePlayerInfo rp in net.RemotePlayers)
                {
                    GUILayout.BeginHorizontal();
                    string distStr = "";
                    if (!Levels.isSpecial() && SceneContext.Instance != null && SceneContext.Instance.Player != null)
                    {
                        float d = Vector3.Distance(SceneContext.Instance.Player.transform.position, rp.Position);
                        distStr = string.Format(" ({0:0}m)", d);
                    }
                    GUILayout.Label(string.Format("• [#{0}] {1}{2}", rp.PlayerId, rp.Name, distStr));
                    if (!Levels.isSpecial() && SceneContext.Instance != null && SceneContext.Instance.Player != null)
                    {
                        if (GUILayout.Button("TP", GUILayout.Width(36)))
                        {
                            MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId localReg = SceneContext.Instance.RegionRegistry != null
                                ? SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId()
                                : MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId.HOME;
                            MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId targetReg =
                                (MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId)rp.RegionSetId;
                            if (!Enum.IsDefined(typeof(MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId), targetReg)
                                || targetReg == MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId.UNSET)
                            {
                                targetReg = MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId.HOME;
                            }
                            if (localReg != targetReg)
                            {
                                string targetName = rp.Name;
                                DeferUiAction(delegate () { net.AddSystemChat("No puedes teletransportarte a " + targetName + ": esta en otra zona/mapa."); });
                            }
                            else
                            {
                                Vector3 targetPos = rp.Position + Vector3.up * 0.5f;
                                DeferUiAction(delegate () { TeleportLocalPlayer(targetPos); });
                            }
                        }
                    }
                    GUILayout.EndHorizontal();
                }
            }
            GUILayout.EndScrollView();

            // Chat box inside menu
            GUILayout.Space(6);
            GUILayout.Label("<b>Chat</b>");
            _chatScroll = GUILayout.BeginScrollView(_chatScroll, GUILayout.Height(125));
            for (int i = 0; i < net.ChatLog.Count; i++)
            {
                ChatEntry ce = net.ChatLog[i];
                string msg = ce.IsSystem
                    ? string.Format("<color=#FFD166>[*] {0}</color>", ce.Text)
                    : string.Format("<b>{0}:</b> {1}", ce.Sender, ce.Text);
                GUILayout.Label(msg);
            }
            GUILayout.EndScrollView();

            GUILayout.BeginHorizontal();
            _chatInput = GUILayout.TextField(_chatInput, 180);
            if (GUILayout.Button("Enviar", GUILayout.Width(70)))
            {
                net.SendChat(_chatInput);
                _chatInput = "";
            }
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private void SaveConnDefaults(int port, bool tcpMode)
        {
            if (Plugin.Instance == null) return;
            if (string.IsNullOrEmpty(Plugin.Instance.CliIpOverride))
            {
                Plugin.Instance.DefaultIp.Value = _ipInput.Trim();
            }
            if (!Plugin.Instance.CliPortOverride.HasValue)
            {
                Plugin.Instance.DefaultPort.Value = port;
            }
            Plugin.Instance.TransportMode.Value = tcpMode ? "TCP" : "UDP";
            Plugin.Instance.Config.Save();
        }

        private void SaveEosDefault()
        {
            if (Plugin.Instance == null) return;
            Plugin.Instance.TransportMode.Value = "EOS";
            Plugin.Instance.Config.Save();
        }

        private void SaveSteamDefault()
        {
            if (Plugin.Instance == null) return;
            Plugin.Instance.TransportMode.Value = "STEAM";
            Plugin.Instance.Config.Save();
        }

        private void SaveRelayDefaults(int relayPort)
        {
            if (Plugin.Instance == null) return;
            Plugin.Instance.RelayHost.Value = _relayHostInput.Trim();
            Plugin.Instance.RelayPort.Value = relayPort;
            Plugin.Instance.TransportMode.Value = "UDP";
            Plugin.Instance.Config.Save();
        }

        private void DrawQaWindow(int id)
        {
            if (Levels.isSpecial() || SceneContext.Instance == null || SceneContext.Instance.Player == null)
            {
                GUILayout.Label("<i>Entra al mundo para usar las herramientas QA.</i>");
                GUI.DragWindow(new Rect(0, 0, 10000, 24));
                return;
            }

            GUILayout.Label("<b>Economia y Llaves</b>");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("+1000 Newbucks"))
            {
                if (SceneContext.Instance.PlayerState != null)
                {
                    SceneContext.Instance.PlayerState.AddCurrency(1000);
                }
            }
            if (GUILayout.Button("+1 Llave Slime"))
            {
                if (SceneContext.Instance.PlayerState != null)
                {
                    SceneContext.Instance.PlayerState.AddKey();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("<b>Spawn delante del jugador</b>");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Pink Slime")) SpawnInFront(Identifiable.Id.PINK_SLIME);
            if (GUILayout.Button("Pink Plort")) SpawnInFront(Identifiable.Id.PINK_PLORT);
            if (GUILayout.Button("Zanahoria")) SpawnInFront(Identifiable.Id.CARROT_VEGGIE);
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("<b>Teletransporte a Bloque A</b>");
            if (GUILayout.Button("TP a Gordo cercano (sin explotar)"))
            {
                TeleportToNearestGordo();
            }
            if (GUILayout.Button("TP a TreasurePod cerrado"))
            {
                TeleportToNearestPod();
            }
            if (GUILayout.Button("TP a Puerta cerrada"))
            {
                TeleportToNearestLockedDoor();
            }

            GUILayout.Space(6);
            GUILayout.Label("<b>Bloque C (Ciencia y Tiempo)</b>");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("+10 Refineria (Pink)"))
            {
                if (SceneContext.Instance.GadgetDirector != null)
                {
                    SceneContext.Instance.GadgetDirector.AddToRefinery(Identifiable.Id.PINK_PLORT, 10, false);
                }
            }
            if (GUILayout.Button("Avanzar +6h"))
            {
                if (SceneContext.Instance.TimeDirector != null)
                {
                    SceneContext.Instance.TimeDirector.FastForwardTo(SceneContext.Instance.TimeDirector.WorldTime() + 21600.0);
                }
            }
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private static void SpawnInFront(Identifiable.Id ident)
        {
            if (GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;
            if (SceneContext.Instance == null || SceneContext.Instance.GameModel == null || SceneContext.Instance.Player == null) return;

            Transform pt = SceneContext.Instance.Player.transform;
            Vector3 pos = pt.position + pt.forward * 3.0f + Vector3.up * 1.0f;
            MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId reg = MonomiPark.SlimeRancher.Regions.RegionRegistry.RegionSetId.HOME;
            if (SceneContext.Instance.RegionRegistry != null)
            {
                reg = SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId();
            }

            if (SessionAuthority.IsClientMode && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.RequestHostSpawnActor(ident, reg, pos, Quaternion.identity, Vector3.zero);
                return;
            }

            GameObject prefab = GameContext.Instance.LookupDirector.GetPrefab(ident);
            if (prefab == null) return;
            SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, Quaternion.identity, false);
        }

        private static void TeleportLocalPlayer(Vector3 targetPos)
        {
            if (SceneContext.Instance == null || SceneContext.Instance.Player == null) return;
            GameObject player = SceneContext.Instance.Player;
            vp_FPController ctrl = player.GetComponent<vp_FPController>();
            if (ctrl != null)
            {
                ctrl.SetPosition(targetPos);
            }
            else
            {
                player.transform.position = targetPos;
            }
        }

        private static void TeleportToNearestGordo()
        {
            if (SceneContext.Instance == null || SceneContext.Instance.Player == null) return;
            GordoEat[] gordos = UnityEngine.Object.FindObjectsOfType<GordoEat>();
            Vector3 myPos = SceneContext.Instance.Player.transform.position;
            GordoEat best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < gordos.Length; i++)
            {
                GordoEat g = gordos[i];
                if (g == null || g.HasPopped()) continue;
                float d = (g.transform.position - myPos).sqrMagnitude;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = g;
                }
            }
            if (best != null)
            {
                TeleportLocalPlayer(best.transform.position - best.transform.forward * 4.0f + Vector3.up * 1.5f);
            }
        }

        private static void TeleportToNearestPod()
        {
            if (SceneContext.Instance == null || SceneContext.Instance.Player == null) return;
            TreasurePod[] pods = UnityEngine.Object.FindObjectsOfType<TreasurePod>();
            Vector3 myPos = SceneContext.Instance.Player.transform.position;
            TreasurePod best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < pods.Length; i++)
            {
                TreasurePod p = pods[i];
                if (p == null || p.CurrState == TreasurePod.State.OPEN) continue;
                float d = (p.transform.position - myPos).sqrMagnitude;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = p;
                }
            }
            if (best != null)
            {
                TeleportLocalPlayer(best.transform.position + Vector3.up * 2.0f + Vector3.forward * 2.0f);
            }
        }

        private static void TeleportToNearestLockedDoor()
        {
            if (SceneContext.Instance == null || SceneContext.Instance.Player == null) return;
            AccessDoor[] doors = UnityEngine.Object.FindObjectsOfType<AccessDoor>();
            Vector3 myPos = SceneContext.Instance.Player.transform.position;
            AccessDoor best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < doors.Length; i++)
            {
                AccessDoor d = doors[i];
                if (d == null || d.CurrState != AccessDoor.State.LOCKED) continue;
                float dist = (d.transform.position - myPos).sqrMagnitude;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = d;
                }
            }
            if (best != null)
            {
                TeleportLocalPlayer(best.transform.position - best.transform.forward * 3.5f + Vector3.up * 1.5f);
            }
        }
    }
}
