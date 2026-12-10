using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    /// <summary>
    /// Epic Online Services (EOS) implementation of ITransport using silent anonymous DeviceID login,
    /// JoinById 6-letter Lobby codes, and EOS P2P with Epic's free global NAT traversal + Relay servers.
    /// Requires ZERO Epic account, ZERO Epic Launcher, ZERO VPN, ZERO port forwarding, and works
    /// across 100% of CGNAT (including double-symmetric CGNAT) and across all game stores (Steam/Epic/GOG).
    /// </summary>
    public sealed class EosTransport : ITransport
    {
        // Public EOS Client credentials (restricted to Peer2Peer / Connect / Lobby / P2P policy)
        private const string EosProductId = "cd15b7d4987240d5ba8d904a91fcc102";
        private const string EosSandboxId = "052500068d334ff4be34785dab91f57a";
        private const string EosDeploymentId = "865293917ea6475ea31855e2c7db1879";
        private const string EosClientId = "xyza7891pzK8lJqHH25zjdfIRDolsGyb";
        private const string EosClientSecret = "a0y2qOZSyvhrwYfZrbhlScAcZtKi/0Tqp+C50e29SXs";

        private const byte ChannelReliable = 0;
        private const byte ChannelUnreliable = 1;

        private const byte FrameSingle = 1;
        private const byte FrameChunk = 2;
        private const byte FrameHello = 3;
        private const byte FrameBye = 4;

        // EOS_P2P_MAX_PACKET_SIZE is 1170 bytes
        private const int MaxSingleWireBytes = 1150;
        private const int MaxChunkBytes = 1140;
        private const int ChunkHeaderBytes = 13; // 1 frame + 4 msgId + 4 totalLen + 2 idx + 2 count
        private const int MaxPacketBytes = 16 * 1024 * 1024;
        private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        private sealed class ChunkAssembly
        {
            public int TotalLen;
            public int TotalChunks;
            public int ReceivedChunks;
            public byte[] Buffer;
            public bool[] Seen;
            public float CreatedAt;
        }

        private enum PendingAction
        {
            None = 0,
            CreateRoom = 1,
            JoinRoom = 2
        }

        private static bool _eosSdkInitialized;
        private IntPtr _platformHandle = IntPtr.Zero;
        private IntPtr _connectHandle = IntPtr.Zero;
        private IntPtr _lobbyHandle = IntPtr.Zero;
        private IntPtr _p2pHandle = IntPtr.Zero;
        private IntPtr _localPuid = IntPtr.Zero;
        private IntPtr _socketIdMem = IntPtr.Zero;
        private IntPtr _recvSocketIdMem = IntPtr.Zero;
        private IntPtr _recvDataMem = IntPtr.Zero;

        private ulong _notifyMemberStatusId;
        private ulong _notifyConnReqId;
        private ulong _notifyConnClosedId;

        private bool _loginInProgress;
        private bool _loggedIn;
        private PendingAction _pendingAction = PendingAction.None;
        private string _pendingJoinCode = "";
        private string _currentLobbyId = "";
        private IntPtr _hostPuid = IntPtr.Zero;
        private IntPtr _oldMigratedHostPuid = IntPtr.Zero;
        private bool _waitingForMigratedHost;
        private float _nextMigrationPollTime;
        private float _nextReassemblyCleanupTime;
        private int _nextPeerId = 2; // Host is always PlayerId 1
        private int _nextMsgId = 1;
        private bool _isRunning;

        private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();
        private readonly Dictionary<int, IntPtr> _peerIdToPuid = new Dictionary<int, IntPtr>();
        private readonly Dictionary<string, int> _puidStrToPeerId = new Dictionary<string, int>();
        private readonly Dictionary<string, ChunkAssembly> _reassembly = new Dictionary<string, ChunkAssembly>();
        private readonly List<string> _staleAssemblyKeys = new List<string>(8);
        private readonly byte[] _recvManagedBuf = new byte[EosNative.MAX_PACKET_SIZE + 16];

        // Pin all native callbacks for the lifetime of this transport instance
        private readonly EosNative.OnCreateDeviceIdCallback _cbCreateDeviceId;
        private readonly EosNative.OnConnectLoginCallback _cbConnectLogin;
        private readonly EosNative.OnCreateLobbyCallback _cbCreateLobby;
        private readonly EosNative.OnJoinLobbyByIdCallback _cbJoinLobbyById;
        private readonly EosNative.OnLeaveLobbyCallback _cbLeaveLobby;
        private readonly EosNative.OnDestroyLobbyCallback _cbDestroyLobby;
        private readonly EosNative.OnLobbyMemberStatusCallback _cbMemberStatus;
        private readonly EosNative.OnIncomingConnectionRequestCallback _cbIncomingConn;
        private readonly EosNative.OnRemoteConnectionClosedCallback _cbConnClosed;

        public NetworkRole Role { get; private set; }
        public bool IsRunning { get { return _isRunning && Role != NetworkRole.Offline; } }
        public string RoomCode { get; private set; }
        public bool IsLoggedIn { get { return _loggedIn && _localPuid != IntPtr.Zero; } }

        public string ConnectionSummary
        {
            get
            {
                if (!IsRunning) return "Sala Online";
                string code = string.IsNullOrEmpty(RoomCode) ? "creando..." : RoomCode;
                return Role == NetworkRole.Host ? ("Sala " + code + " (Host)") : ("Sala " + code + " (EOS)");
            }
        }

        public EosTransport()
        {
            _cbCreateDeviceId = OnCreateDeviceIdComplete;
            _cbConnectLogin = OnConnectLoginComplete;
            _cbCreateLobby = OnCreateLobbyComplete;
            _cbJoinLobbyById = OnJoinLobbyByIdComplete;
            _cbLeaveLobby = OnLeaveLobbyComplete;
            _cbDestroyLobby = OnDestroyLobbyComplete;
            _cbMemberStatus = OnLobbyMemberStatusReceived;
            _cbIncomingConn = OnIncomingConnectionRequest;
            _cbConnClosed = OnRemoteConnectionClosed;
            RoomCode = "";
        }

        public static bool IsAvailable()
        {
            return EosNative.TryEnsureLoaded();
        }

        public static string UnavailableReason
        {
            get { return EosNative.LastLoadError; }
        }

        public void TickPlatform()
        {
            if (_platformHandle != IntPtr.Zero)
            {
                try { EosNative.EOS_Platform_Tick(_platformHandle); }
                catch { }
            }
        }

        private bool EnsurePlatformInitialized(out string error)
        {
            error = null;
            if (_platformHandle != IntPtr.Zero) return true;

            if (!EosNative.TryEnsureLoaded())
            {
                error = string.IsNullOrEmpty(EosNative.LastLoadError)
                    ? "EOSSDK-Win64-Shipping.dll no encontrado."
                    : EosNative.LastLoadError;
                return false;
            }

            try
            {
                if (!_eosSdkInitialized)
                {
                    IntPtr pName = EosNative.AllocUtf8("SlimeRancherMP");
                    IntPtr pVer = EosNative.AllocUtf8(Plugin.PluginVersion);
                    try
                    {
                        EosNative.InitializeOptions initOpts = new EosNative.InitializeOptions();
                        initOpts.ApiVersion = EosNative.INITIALIZE_API_LATEST;
                        initOpts.ProductName = pName;
                        initOpts.ProductVersion = pVer;
                        int initRes = EosNative.EOS_Initialize(ref initOpts);
                        if (initRes != EosNative.ResultSuccess && initRes != EosNative.ResultAlreadyConfigured)
                        {
                            error = "EOS_Initialize fallo (codigo " + initRes + ").";
                            return false;
                        }
                        _eosSdkInitialized = true;
                    }
                    finally
                    {
                        EosNative.FreePtr(ref pName);
                        EosNative.FreePtr(ref pVer);
                    }
                }

                string cacheDir = Path.Combine(Path.GetTempPath(), "SlimeRancherMP_EOS");
                if (!Directory.Exists(cacheDir)) Directory.CreateDirectory(cacheDir);

                IntPtr prodPtr = EosNative.AllocUtf8(EosProductId);
                IntPtr sandPtr = EosNative.AllocUtf8(EosSandboxId);
                IntPtr depPtr = EosNative.AllocUtf8(EosDeploymentId);
                IntPtr cidPtr = EosNative.AllocUtf8(EosClientId);
                IntPtr csecPtr = EosNative.AllocUtf8(EosClientSecret);
                IntPtr cachePtr = EosNative.AllocUtf8(cacheDir);

                try
                {
                    EosNative.PlatformOptions opts = new EosNative.PlatformOptions();
                    opts.ApiVersion = EosNative.OPTIONS_API_LATEST;
                    opts.ProductId = prodPtr;
                    opts.SandboxId = sandPtr;
                    opts.DeploymentId = depPtr;
                    opts.ClientCredentials.ClientId = cidPtr;
                    opts.ClientCredentials.ClientSecret = csecPtr;
                    opts.IsServer = 0;
                    opts.Flags = EosNative.PlatformFlagDisableOverlay | EosNative.PlatformFlagDisableSocialOverlay;
                    opts.CacheDirectory = cachePtr;

                    _platformHandle = EosNative.EOS_Platform_Create(ref opts);
                }
                finally
                {
                    EosNative.FreePtr(ref prodPtr);
                    EosNative.FreePtr(ref sandPtr);
                    EosNative.FreePtr(ref depPtr);
                    EosNative.FreePtr(ref cidPtr);
                    EosNative.FreePtr(ref csecPtr);
                    EosNative.FreePtr(ref cachePtr);
                }

                if (_platformHandle == IntPtr.Zero)
                {
                    error = "EOS_Platform_Create devolvio handle nulo (revisa credenciales EOS).";
                    return false;
                }

                _connectHandle = EosNative.EOS_Platform_GetConnectInterface(_platformHandle);
                _lobbyHandle = EosNative.EOS_Platform_GetLobbyInterface(_platformHandle);
                _p2pHandle = EosNative.EOS_Platform_GetP2PInterface(_platformHandle);

                // Pre-allocate reusable unmanaged buffers for SocketId and ReceivePacket
                AllocateFixedBuffers();

                // Allow direct P2P with automatic fallback to Epic's free Relay servers (bypasses 100% CGNAT)
                EosNative.SetRelayControlOptions relayOpts = new EosNative.SetRelayControlOptions();
                relayOpts.ApiVersion = EosNative.SETRELAYCONTROL_API_LATEST;
                relayOpts.RelayControl = EosNative.RelayControlAllowRelays;
                EosNative.EOS_P2P_SetRelayControl(_p2pHandle, ref relayOpts);

                // Register Lobby member status notification
                EosNative.AddNotifyLobbyMemberStatusReceivedOptions memOpts = new EosNative.AddNotifyLobbyMemberStatusReceivedOptions();
                memOpts.ApiVersion = EosNative.ADDNOTIFYLOBBYMEMBERSTATUSRECEIVED_API_LATEST;
                _notifyMemberStatusId = EosNative.EOS_Lobby_AddNotifyLobbyMemberStatusReceived(_lobbyHandle, ref memOpts, IntPtr.Zero, _cbMemberStatus);

                Plugin.Log.LogInfo("[SRMP] Plataforma EOS inicializada correctamente (modo silencioso sin overlay).");
                return true;
            }
            catch (Exception ex)
            {
                error = "Error inicializando EOS: " + ex.Message;
                return false;
            }
        }

        private void AllocateFixedBuffers()
        {
            if (_socketIdMem == IntPtr.Zero)
            {
                // EOS_P2P_SocketId: int32 ApiVersion (4 B) + char[33] SocketName (33 B), pad to 40 B
                _socketIdMem = Marshal.AllocHGlobal(40);
                for (int i = 0; i < 40; i++) Marshal.WriteByte(_socketIdMem, i, 0);
                Marshal.WriteInt32(_socketIdMem, 0, EosNative.SOCKETID_API_LATEST);
                byte[] nameBytes = Encoding.ASCII.GetBytes("SRMP");
                Marshal.Copy(nameBytes, 0, new IntPtr(_socketIdMem.ToInt64() + 4), nameBytes.Length);
            }
            if (_recvSocketIdMem == IntPtr.Zero)
            {
                _recvSocketIdMem = Marshal.AllocHGlobal(40);
                for (int i = 0; i < 40; i++) Marshal.WriteByte(_recvSocketIdMem, i, 0);
            }
            if (_recvDataMem == IntPtr.Zero)
            {
                _recvDataMem = Marshal.AllocHGlobal(EosNative.MAX_PACKET_SIZE + 16);
            }
        }

        public void ReleasePlatform()
        {
            Stop();
            if (_platformHandle != IntPtr.Zero)
            {
                try
                {
                    if (_notifyConnReqId != 0UL && _p2pHandle != IntPtr.Zero)
                    {
                        EosNative.EOS_P2P_RemoveNotifyPeerConnectionRequest(_p2pHandle, _notifyConnReqId);
                        _notifyConnReqId = 0UL;
                    }
                    if (_notifyConnClosedId != 0UL && _p2pHandle != IntPtr.Zero)
                    {
                        EosNative.EOS_P2P_RemoveNotifyPeerConnectionClosed(_p2pHandle, _notifyConnClosedId);
                        _notifyConnClosedId = 0UL;
                    }
                    if (_notifyMemberStatusId != 0UL && _lobbyHandle != IntPtr.Zero)
                    {
                        EosNative.EOS_Lobby_RemoveNotifyLobbyMemberStatusReceived(_lobbyHandle, _notifyMemberStatusId);
                        _notifyMemberStatusId = 0UL;
                    }
                    EosNative.EOS_Platform_Release(_platformHandle);
                }
                catch { }
                _platformHandle = IntPtr.Zero;
                _connectHandle = IntPtr.Zero;
                _lobbyHandle = IntPtr.Zero;
                _p2pHandle = IntPtr.Zero;
                _localPuid = IntPtr.Zero;
                _loggedIn = false;
                _loginInProgress = false;
            }
            EosNative.FreePtr(ref _socketIdMem);
            EosNative.FreePtr(ref _recvSocketIdMem);
            EosNative.FreePtr(ref _recvDataMem);
        }

        // --- ITransport Entry Points ---

        public bool StartHost(int port, out string error)
        {
            return StartEosHost(out error);
        }

        public bool StartEosHost(out string error)
        {
            Stop();
            if (!EnsurePlatformInitialized(out error)) return false;

            Role = NetworkRole.Host;
            _isRunning = true;
            _nextPeerId = 2;
            RoomCode = GenerateRoomCode();
            _currentLobbyId = "";
            _pendingAction = PendingAction.CreateRoom;

            if (_loggedIn && _localPuid != IntPtr.Zero)
            {
                ExecutePendingAction();
            }
            else
            {
                BeginAnonymousDeviceIdLogin();
            }
            return true;
        }

        public bool ConnectClient(string host, int port, out string error)
        {
            return ConnectEosRoom(host, out error);
        }

        public bool ConnectEosRoom(string roomCode, out string error)
        {
            error = null;
            string cleaned = NormalizeCode(roomCode);
            if (cleaned.Length < 4)
            {
                error = "Introduce un codigo de sala valido (6 letras/numeros).";
                return false;
            }

            Stop();
            if (!EnsurePlatformInitialized(out error)) return false;

            Role = NetworkRole.Client;
            _isRunning = true;
            RoomCode = cleaned;
            _pendingJoinCode = cleaned;
            _currentLobbyId = "";
            _pendingAction = PendingAction.JoinRoom;

            if (_loggedIn && _localPuid != IntPtr.Zero)
            {
                ExecutePendingAction();
            }
            else
            {
                BeginAnonymousDeviceIdLogin();
            }
            return true;
        }

        public bool PromoteClientToEosHost(out string error)
        {
            error = null;
            if (!_loggedIn || string.IsNullOrEmpty(_currentLobbyId))
            {
                error = "No hay sala EOS activa para migrar.";
                return false;
            }

            if (_hostPuid != IntPtr.Zero)
            {
                CloseP2PWith(_hostPuid);
            }
            _hostPuid = IntPtr.Zero;
            _oldMigratedHostPuid = IntPtr.Zero;
            _waitingForMigratedHost = false;
            _peerIdToPuid.Clear();
            _puidStrToPeerId.Clear();
            _reassembly.Clear();
            _nextPeerId = 2;
            Role = NetworkRole.Host;
            _isRunning = true;
            return true;
        }

        public void BeginWaitingForMigratedHost()
        {
            if (Role != NetworkRole.Client || string.IsNullOrEmpty(_currentLobbyId)) return;
            _oldMigratedHostPuid = _hostPuid;
            if (_hostPuid != IntPtr.Zero)
            {
                CloseP2PWith(_hostPuid);
            }
            _hostPuid = IntPtr.Zero;
            _reassembly.Clear();
            _waitingForMigratedHost = true;
            _nextMigrationPollTime = Time.realtimeSinceStartup + 0.35f;
        }

        public void Stop()
        {
            if (_platformHandle != IntPtr.Zero && _loggedIn && _localPuid != IntPtr.Zero)
            {
                try
                {
                    if (Role == NetworkRole.Host)
                    {
                        foreach (IntPtr puid in _peerIdToPuid.Values)
                        {
                            SendControlByte(puid, FrameBye);
                            CloseP2PWith(puid);
                        }
                    }
                    else if (Role == NetworkRole.Client && _hostPuid != IntPtr.Zero)
                    {
                        SendControlByte(_hostPuid, FrameBye);
                        CloseP2PWith(_hostPuid);
                    }

                    if (!string.IsNullOrEmpty(_currentLobbyId) && _lobbyHandle != IntPtr.Zero)
                    {
                        IntPtr lidPtr = EosNative.AllocUtf8(_currentLobbyId);
                        try
                        {
                            if (Role == NetworkRole.Host && _peerIdToPuid.Count == 0)
                            {
                                EosNative.DestroyLobbyOptions dOpts = new EosNative.DestroyLobbyOptions();
                                dOpts.ApiVersion = EosNative.DESTROYLOBBY_API_LATEST;
                                dOpts.LocalUserId = _localPuid;
                                dOpts.LobbyId = lidPtr;
                                EosNative.EOS_Lobby_DestroyLobby(_lobbyHandle, ref dOpts, IntPtr.Zero, _cbDestroyLobby);
                            }
                            else
                            {
                                // LeaveLobby allows EOS automatic host migration when other peers remain!
                                EosNative.LeaveLobbyOptions lOpts = new EosNative.LeaveLobbyOptions();
                                lOpts.ApiVersion = EosNative.LEAVELOBBY_API_LATEST;
                                lOpts.LocalUserId = _localPuid;
                                lOpts.LobbyId = lidPtr;
                                EosNative.EOS_Lobby_LeaveLobby(_lobbyHandle, ref lOpts, IntPtr.Zero, _cbLeaveLobby);
                            }
                        }
                        finally
                        {
                            EosNative.FreePtr(ref lidPtr);
                        }
                    }
                }
                catch { }
            }

            _peerIdToPuid.Clear();
            _puidStrToPeerId.Clear();
            _reassembly.Clear();
            _events.Clear();
            _currentLobbyId = "";
            _hostPuid = IntPtr.Zero;
            _oldMigratedHostPuid = IntPtr.Zero;
            _waitingForMigratedHost = false;
            _pendingAction = PendingAction.None;
            _pendingJoinCode = "";
            RoomCode = "";
            Role = NetworkRole.Offline;
            _isRunning = false;
        }

        public void SendToServer(PacketType type, byte[] payload, bool reliable)
        {
            if (Role != NetworkRole.Client || !_isRunning || _hostPuid == IntPtr.Zero || _waitingForMigratedHost) return;
            SendPacketToPuid(_hostPuid, type, payload, reliable);
        }

        public void SendToPeer(int peerId, PacketType type, byte[] payload, bool reliable)
        {
            if (Role != NetworkRole.Host || !_isRunning) return;
            IntPtr target;
            if (_peerIdToPuid.TryGetValue(peerId, out target) && target != IntPtr.Zero)
            {
                SendPacketToPuid(target, type, payload, reliable);
            }
        }

        public void Broadcast(PacketType type, byte[] payload, int exceptPeerId, bool reliable)
        {
            if (Role != NetworkRole.Host || !_isRunning || _peerIdToPuid.Count == 0) return;
            foreach (KeyValuePair<int, IntPtr> kv in _peerIdToPuid)
            {
                if (kv.Key == exceptPeerId) continue;
                if (kv.Value != IntPtr.Zero)
                {
                    SendPacketToPuid(kv.Value, type, payload, reliable);
                }
            }
        }

        public void DisconnectPeer(int peerId)
        {
            if (Role != NetworkRole.Host) return;
            IntPtr target;
            if (_peerIdToPuid.TryGetValue(peerId, out target))
            {
                string key = EosNative.ProductUserIdToString(target);
                _peerIdToPuid.Remove(peerId);
                _puidStrToPeerId.Remove(key);
                SendControlByte(target, FrameBye);
                CloseP2PWith(target);
            }
        }

        public void DrainEvents(List<TransportEvent> output)
        {
            output.Clear();
            TickPlatform();
            if (!_isRunning) return;

            if (_loggedIn && _localPuid != IntPtr.Zero && _p2pHandle != IntPtr.Zero)
            {
                PollIncomingP2PPackets();
            }

            float now = Time.realtimeSinceStartup;
            if (_waitingForMigratedHost && now >= _nextMigrationPollTime)
            {
                _nextMigrationPollTime = now + 0.35f;
                TryConnectToMigratedHost();
            }

            if (now >= _nextReassemblyCleanupTime && _reassembly.Count > 0)
            {
                _nextReassemblyCleanupTime = now + 10.0f;
                _staleAssemblyKeys.Clear();
                foreach (KeyValuePair<string, ChunkAssembly> kv in _reassembly)
                {
                    if ((now - kv.Value.CreatedAt) > 30.0f)
                    {
                        _staleAssemblyKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _staleAssemblyKeys.Count; i++)
                {
                    _reassembly.Remove(_staleAssemblyKeys[i]);
                }
            }

            while (_events.Count > 0)
            {
                output.Add(_events.Dequeue());
            }
        }

        // --- Silent Anonymous DeviceID Auth ---

        private void BeginAnonymousDeviceIdLogin()
        {
            if (_loginInProgress || _connectHandle == IntPtr.Zero) return;
            _loginInProgress = true;

            string model = string.IsNullOrEmpty(SystemInfo.deviceModel) ? "WindowsPC" : SystemInfo.deviceModel;
            if (model.Length > 60) model = model.Substring(0, 60);

            IntPtr modelPtr = EosNative.AllocUtf8(model);
            try
            {
                EosNative.CreateDeviceIdOptions opts = new EosNative.CreateDeviceIdOptions();
                opts.ApiVersion = EosNative.CREATEDEVICEID_API_LATEST;
                opts.DeviceModel = modelPtr;
                EosNative.EOS_Connect_CreateDeviceId(_connectHandle, ref opts, IntPtr.Zero, _cbCreateDeviceId);
            }
            finally
            {
                EosNative.FreePtr(ref modelPtr);
            }
        }

        private void OnCreateDeviceIdComplete(ref EosNative.CreateDeviceIdCallbackInfo data)
        {
            if (data.ResultCode != EosNative.ResultSuccess && data.ResultCode != EosNative.ResultDuplicateNotAllowed)
            {
                _loginInProgress = false;
                EmitAuthFailure("EOS CreateDeviceId fallo (codigo " + data.ResultCode + ").");
                return;
            }

            string displayName = (Plugin.Instance != null && !string.IsNullOrEmpty(Plugin.Instance.EffectivePlayerName))
                ? Plugin.Instance.EffectivePlayerName
                : "Rancher";
            if (displayName.Length > 30) displayName = displayName.Substring(0, 30);

            IntPtr namePtr = EosNative.AllocUtf8(displayName);
            IntPtr credsMem = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(EosNative.ConnectCredentials)));
            IntPtr infoMem = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(EosNative.UserLoginInfo)));

            try
            {
                EosNative.ConnectCredentials creds = new EosNative.ConnectCredentials();
                creds.ApiVersion = EosNative.CREDENTIALS_API_LATEST;
                creds.Token = IntPtr.Zero;
                creds.Type = EosNative.ExternalCredentialDeviceIdAccessToken;
                Marshal.StructureToPtr(creds, credsMem, false);

                EosNative.UserLoginInfo info = new EosNative.UserLoginInfo();
                info.ApiVersion = EosNative.USERLOGININFO_API_LATEST;
                info.DisplayName = namePtr;
                info.NsaIdToken = IntPtr.Zero;
                Marshal.StructureToPtr(info, infoMem, false);

                EosNative.ConnectLoginOptions loginOpts = new EosNative.ConnectLoginOptions();
                loginOpts.ApiVersion = EosNative.LOGIN_API_LATEST;
                loginOpts.Credentials = credsMem;
                loginOpts.UserLoginInfo = infoMem;
                EosNative.EOS_Connect_Login(_connectHandle, ref loginOpts, IntPtr.Zero, _cbConnectLogin);
            }
            finally
            {
                Marshal.FreeHGlobal(infoMem);
                Marshal.FreeHGlobal(credsMem);
                EosNative.FreePtr(ref namePtr);
            }
        }

        private void OnConnectLoginComplete(ref EosNative.ConnectLoginCallbackInfo data)
        {
            _loginInProgress = false;
            if (data.ResultCode != EosNative.ResultSuccess || data.LocalUserId == IntPtr.Zero)
            {
                EmitAuthFailure("EOS Connect Login fallo (codigo " + data.ResultCode + ").");
                return;
            }

            _localPuid = data.LocalUserId;
            _loggedIn = true;
            RegisterP2PNotifications();

            Plugin.Log.LogInfo("[SRMP] EOS DeviceID autenticado (PUID: " + EosNative.ProductUserIdToString(_localPuid) + ").");
            ExecutePendingAction();
        }

        private void RegisterP2PNotifications()
        {
            if (_p2pHandle == IntPtr.Zero || _localPuid == IntPtr.Zero) return;
            if (_notifyConnReqId == 0UL)
            {
                EosNative.AddNotifyPeerConnectionRequestOptions reqOpts = new EosNative.AddNotifyPeerConnectionRequestOptions();
                reqOpts.ApiVersion = EosNative.ADDNOTIFYPEERCONNECTIONREQUEST_API_LATEST;
                reqOpts.LocalUserId = _localPuid;
                reqOpts.SocketId = _socketIdMem;
                _notifyConnReqId = EosNative.EOS_P2P_AddNotifyPeerConnectionRequest(_p2pHandle, ref reqOpts, IntPtr.Zero, _cbIncomingConn);
            }
            if (_notifyConnClosedId == 0UL)
            {
                EosNative.AddNotifyPeerConnectionClosedOptions closedOpts = new EosNative.AddNotifyPeerConnectionClosedOptions();
                closedOpts.ApiVersion = EosNative.ADDNOTIFYPEERCONNECTIONCLOSED_API_LATEST;
                closedOpts.LocalUserId = _localPuid;
                closedOpts.SocketId = _socketIdMem;
                _notifyConnClosedId = EosNative.EOS_P2P_AddNotifyPeerConnectionClosed(_p2pHandle, ref closedOpts, IntPtr.Zero, _cbConnClosed);
            }
        }

        private void EmitAuthFailure(string msg)
        {
            bool wasClient = Role == NetworkRole.Client;
            _pendingAction = PendingAction.None;
            Role = NetworkRole.Offline;
            _isRunning = false;
            _events.Enqueue(new TransportEvent
            {
                Kind = wasClient ? TransportEvent.EventKind.ClientDisconnected : TransportEvent.EventKind.Error,
                Message = msg
            });
        }

        // --- Lobby Creation & Joining (6-letter JoinById) ---

        private void ExecutePendingAction()
        {
            if (!_isRunning || !_loggedIn || _localPuid == IntPtr.Zero) return;

            PendingAction act = _pendingAction;
            _pendingAction = PendingAction.None;

            if (act == PendingAction.CreateRoom)
            {
                string lobbyIdStr = BuildLobbyId(RoomCode);
                IntPtr bucketPtr = EosNative.AllocUtf8("SRMP4");
                IntPtr lobbyIdPtr = EosNative.AllocUtf8(lobbyIdStr);
                try
                {
                    EosNative.CreateLobbyOptions opts = new EosNative.CreateLobbyOptions();
                    opts.ApiVersion = EosNative.CREATELOBBY_API_LATEST;
                    opts.LocalUserId = _localPuid;
                    opts.MaxLobbyMembers = 8;
                    opts.PermissionLevel = EosNative.LobbyPermissionPublicAdvertised;
                    opts.PresenceEnabled = 0;
                    opts.AllowInvites = 1;
                    opts.BucketId = bucketPtr;
                    opts.DisableHostMigration = 0;
                    opts.EnableRTCRoom = 0;
                    opts.LobbyId = lobbyIdPtr;
                    opts.EnableJoinById = 1;
                    opts.RejoinAfterKickRequiresInvite = 0;
                    opts.CrossplayOptOut = 0;

                    EosNative.EOS_Lobby_CreateLobby(_lobbyHandle, ref opts, IntPtr.Zero, _cbCreateLobby);
                }
                finally
                {
                    EosNative.FreePtr(ref lobbyIdPtr);
                    EosNative.FreePtr(ref bucketPtr);
                }
            }
            else if (act == PendingAction.JoinRoom)
            {
                string lobbyIdStr = BuildLobbyId(_pendingJoinCode);
                IntPtr lobbyIdPtr = EosNative.AllocUtf8(lobbyIdStr);
                try
                {
                    EosNative.JoinLobbyByIdOptions opts = new EosNative.JoinLobbyByIdOptions();
                    opts.ApiVersion = EosNative.JOINLOBBYBYID_API_LATEST;
                    opts.LobbyId = lobbyIdPtr;
                    opts.LocalUserId = _localPuid;
                    opts.PresenceEnabled = 0;
                    opts.CrossplayOptOut = 0;

                    EosNative.EOS_Lobby_JoinLobbyById(_lobbyHandle, ref opts, IntPtr.Zero, _cbJoinLobbyById);
                }
                finally
                {
                    EosNative.FreePtr(ref lobbyIdPtr);
                }
            }
        }

        private void OnCreateLobbyComplete(ref EosNative.CreateLobbyCallbackInfo data)
        {
            if (Role != NetworkRole.Host || !_isRunning) return;

            if (data.ResultCode != EosNative.ResultSuccess)
            {
                string msg = "No se pudo crear sala EOS (codigo " + data.ResultCode + ").";
                Stop();
                _events.Enqueue(new TransportEvent { Kind = TransportEvent.EventKind.Error, Message = msg });
                return;
            }

            _currentLobbyId = EosNative.PtrToUtf8(data.LobbyId);
            _events.Enqueue(new TransportEvent
            {
                Kind = TransportEvent.EventKind.Error,
                Message = "Sala EOS creada! Codigo: " + RoomCode + " (compartelo con tus amigos)"
            });
        }

        private void OnJoinLobbyByIdComplete(ref EosNative.JoinLobbyByIdCallbackInfo data)
        {
            if (Role != NetworkRole.Client || !_isRunning) return;

            if (data.ResultCode != EosNative.ResultSuccess)
            {
                string reason = data.ResultCode == EosNative.ResultNotFound
                    ? ("No existe ninguna sala activa con codigo " + RoomCode + ".")
                    : ("No se pudo unir a sala EOS (codigo " + data.ResultCode + ").");
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientDisconnected,
                    Message = reason
                });
                return;
            }

            _currentLobbyId = EosNative.PtrToUtf8(data.LobbyId);
            IntPtr owner = QueryCurrentLobbyOwner();
            if (owner == IntPtr.Zero || owner == _localPuid)
            {
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientDisconnected,
                    Message = owner == _localPuid
                        ? "No puedes unirte a tu propia sala EOS desde el mismo PC."
                        : "La sala EOS no tiene un Host activo."
                });
                return;
            }

            _hostPuid = owner;
            AcceptP2PFrom(_hostPuid);
            SendControlByte(_hostPuid, FrameHello);
            _events.Enqueue(new TransportEvent { Kind = TransportEvent.EventKind.ClientConnected });
        }

        private void OnLeaveLobbyComplete(ref EosNative.LeaveLobbyCallbackInfo data) { }
        private void OnDestroyLobbyComplete(ref EosNative.DestroyLobbyCallbackInfo data) { }

        private void OnLobbyMemberStatusReceived(ref EosNative.LobbyMemberStatusReceivedCallbackInfo data)
        {
            if (!_isRunning || string.IsNullOrEmpty(_currentLobbyId)) return;
            string lid = EosNative.PtrToUtf8(data.LobbyId);
            if (!string.Equals(lid, _currentLobbyId, StringComparison.Ordinal)) return;

            IntPtr target = data.TargetUserId;
            int status = data.CurrentStatus;
            bool left = status == EosNative.LobbyMemberStatusLeft
                || status == EosNative.LobbyMemberStatusDisconnected
                || status == EosNative.LobbyMemberStatusKicked
                || status == EosNative.LobbyMemberStatusClosed;

            if (Role == NetworkRole.Host && left && target != IntPtr.Zero)
            {
                string key = EosNative.ProductUserIdToString(target);
                int peerId;
                if (_puidStrToPeerId.TryGetValue(key, out peerId))
                {
                    RemoveHostPeer(key, peerId, target);
                }
            }
            else if (Role == NetworkRole.Client)
            {
                if (left && !_waitingForMigratedHost && _hostPuid != IntPtr.Zero && target == _hostPuid)
                {
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.HostMigrated,
                        PeerId = 0,
                        Message = "El Host salio de la sala EOS."
                    });
                }
                else if (status == EosNative.LobbyMemberStatusPromoted && _waitingForMigratedHost)
                {
                    TryConnectToMigratedHost();
                }
            }
        }

        private void TryConnectToMigratedHost()
        {
            if (!_waitingForMigratedHost || string.IsNullOrEmpty(_currentLobbyId)) return;
            IntPtr newOwner = QueryCurrentLobbyOwner();
            if (newOwner == IntPtr.Zero || newOwner == _localPuid || newOwner == _oldMigratedHostPuid) return;

            _hostPuid = newOwner;
            _waitingForMigratedHost = false;
            AcceptP2PFrom(_hostPuid);
            SendControlByte(_hostPuid, FrameHello);
            _events.Enqueue(new TransportEvent
            {
                Kind = TransportEvent.EventKind.HostMigrated,
                PeerId = 1,
                Message = RoomCode
            });
            _events.Enqueue(new TransportEvent { Kind = TransportEvent.EventKind.ClientConnected });
        }

        private IntPtr QueryCurrentLobbyOwner()
        {
            if (_lobbyHandle == IntPtr.Zero || _localPuid == IntPtr.Zero || string.IsNullOrEmpty(_currentLobbyId)) return IntPtr.Zero;

            IntPtr lidPtr = EosNative.AllocUtf8(_currentLobbyId);
            IntPtr detailsHandle = IntPtr.Zero;
            try
            {
                EosNative.CopyLobbyDetailsHandleOptions opts = new EosNative.CopyLobbyDetailsHandleOptions();
                opts.ApiVersion = EosNative.COPYLOBBYDETAILSHANDLE_API_LATEST;
                opts.LobbyId = lidPtr;
                opts.LocalUserId = _localPuid;
                int res = EosNative.EOS_Lobby_CopyLobbyDetailsHandle(_lobbyHandle, ref opts, out detailsHandle);
                if (res != EosNative.ResultSuccess || detailsHandle == IntPtr.Zero) return IntPtr.Zero;

                EosNative.LobbyDetailsGetLobbyOwnerOptions oOpts = new EosNative.LobbyDetailsGetLobbyOwnerOptions();
                oOpts.ApiVersion = EosNative.LOBBYDETAILS_GETLOBBYOWNER_API_LATEST;
                return EosNative.EOS_LobbyDetails_GetLobbyOwner(detailsHandle, ref oOpts);
            }
            finally
            {
                if (detailsHandle != IntPtr.Zero) EosNative.EOS_LobbyDetails_Release(detailsHandle);
                EosNative.FreePtr(ref lidPtr);
            }
        }

        private bool IsLobbyMember(IntPtr puid)
        {
            if (puid == IntPtr.Zero || _lobbyHandle == IntPtr.Zero || _localPuid == IntPtr.Zero || string.IsNullOrEmpty(_currentLobbyId)) return false;

            IntPtr lidPtr = EosNative.AllocUtf8(_currentLobbyId);
            IntPtr detailsHandle = IntPtr.Zero;
            try
            {
                EosNative.CopyLobbyDetailsHandleOptions opts = new EosNative.CopyLobbyDetailsHandleOptions();
                opts.ApiVersion = EosNative.COPYLOBBYDETAILSHANDLE_API_LATEST;
                opts.LobbyId = lidPtr;
                opts.LocalUserId = _localPuid;
                int res = EosNative.EOS_Lobby_CopyLobbyDetailsHandle(_lobbyHandle, ref opts, out detailsHandle);
                if (res != EosNative.ResultSuccess || detailsHandle == IntPtr.Zero) return false;

                EosNative.LobbyDetailsGetMemberCountOptions cOpts = new EosNative.LobbyDetailsGetMemberCountOptions();
                cOpts.ApiVersion = EosNative.LOBBYDETAILS_GETMEMBERCOUNT_API_LATEST;
                uint count = EosNative.EOS_LobbyDetails_GetMemberCount(detailsHandle, ref cOpts);

                for (uint i = 0; i < count; i++)
                {
                    EosNative.LobbyDetailsGetMemberByIndexOptions mOpts = new EosNative.LobbyDetailsGetMemberByIndexOptions();
                    mOpts.ApiVersion = EosNative.LOBBYDETAILS_GETMEMBERBYINDEX_API_LATEST;
                    mOpts.MemberIndex = i;
                    if (EosNative.EOS_LobbyDetails_GetMemberByIndex(detailsHandle, ref mOpts) == puid)
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                if (detailsHandle != IntPtr.Zero) EosNative.EOS_LobbyDetails_Release(detailsHandle);
                EosNative.FreePtr(ref lidPtr);
            }
        }

        // --- P2P Connection Callbacks & Packet I/O ---

        private void OnIncomingConnectionRequest(ref EosNative.OnIncomingConnectionRequestInfo data)
        {
            if (!_isRunning || data.RemoteUserId == IntPtr.Zero) return;
            if (!IsLobbyMember(data.RemoteUserId)) return;

            AcceptP2PFrom(data.RemoteUserId);
            if (Role == NetworkRole.Host)
            {
                EnsureHostPeerRegistered(data.RemoteUserId);
            }
        }

        private void OnRemoteConnectionClosed(ref EosNative.OnRemoteConnectionClosedInfo data)
        {
            if (!_isRunning || data.RemoteUserId == IntPtr.Zero) return;

            if (Role == NetworkRole.Host)
            {
                string key = EosNative.ProductUserIdToString(data.RemoteUserId);
                int peerId;
                if (_puidStrToPeerId.TryGetValue(key, out peerId))
                {
                    RemoveHostPeer(key, peerId, data.RemoteUserId);
                }
            }
            else if (Role == NetworkRole.Client && !_waitingForMigratedHost && data.RemoteUserId == _hostPuid)
            {
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.HostMigrated,
                    PeerId = 0,
                    Message = "Conexion EOS P2P cerrada con el Host (razon " + data.Reason + ")."
                });
            }
        }

        private void AcceptP2PFrom(IntPtr remotePuid)
        {
            if (_p2pHandle == IntPtr.Zero || _localPuid == IntPtr.Zero || remotePuid == IntPtr.Zero) return;
            EosNative.AcceptConnectionOptions opts = new EosNative.AcceptConnectionOptions();
            opts.ApiVersion = EosNative.ACCEPTCONNECTION_API_LATEST;
            opts.LocalUserId = _localPuid;
            opts.RemoteUserId = remotePuid;
            opts.SocketId = _socketIdMem;
            EosNative.EOS_P2P_AcceptConnection(_p2pHandle, ref opts);
        }

        private void CloseP2PWith(IntPtr remotePuid)
        {
            if (_p2pHandle == IntPtr.Zero || _localPuid == IntPtr.Zero || remotePuid == IntPtr.Zero) return;
            EosNative.CloseConnectionOptions opts = new EosNative.CloseConnectionOptions();
            opts.ApiVersion = EosNative.CLOSECONNECTION_API_LATEST;
            opts.LocalUserId = _localPuid;
            opts.RemoteUserId = remotePuid;
            opts.SocketId = _socketIdMem;
            EosNative.EOS_P2P_CloseConnection(_p2pHandle, ref opts);
        }

        private void SendControlByte(IntPtr targetPuid, byte frameType)
        {
            byte[] buf = new byte[] { frameType };
            SendRawP2P(targetPuid, buf, buf.Length, ChannelReliable, EosNative.ReliabilityReliableOrdered);
        }

        private void SendPacketToPuid(IntPtr targetPuid, PacketType type, byte[] payload, bool reliable)
        {
            int payloadLen = payload != null ? payload.Length : 0;
            int wireLen = 1 + payloadLen;
            if (wireLen > MaxPacketBytes) return;

            if (wireLen <= MaxSingleWireBytes)
            {
                byte[] pkt = new byte[1 + wireLen];
                pkt[0] = FrameSingle;
                pkt[1] = (byte)type;
                if (payloadLen > 0) Buffer.BlockCopy(payload, 0, pkt, 2, payloadLen);
                byte ch = reliable ? ChannelReliable : ChannelUnreliable;
                int rel = reliable ? EosNative.ReliabilityReliableOrdered : EosNative.ReliabilityUnreliableUnordered;
                SendRawP2P(targetPuid, pkt, pkt.Length, ch, rel);
                return;
            }

            // Large packet (e.g. WorldSaveData / WorldReplicaSync): split into 1140-byte reliable chunks
            byte[] fullWire = new byte[wireLen];
            fullWire[0] = (byte)type;
            if (payloadLen > 0) Buffer.BlockCopy(payload, 0, fullWire, 1, payloadLen);

            int msgId = _nextMsgId++;
            int totalChunks = (wireLen + MaxChunkBytes - 1) / MaxChunkBytes;
            for (int c = 0; c < totalChunks; c++)
            {
                int offset = c * MaxChunkBytes;
                int len = Math.Min(MaxChunkBytes, wireLen - offset);
                byte[] chunk = new byte[ChunkHeaderBytes + len];
                chunk[0] = FrameChunk;
                WriteInt32LE(chunk, 1, msgId);
                WriteInt32LE(chunk, 5, wireLen);
                WriteUInt16LE(chunk, 9, (ushort)c);
                WriteUInt16LE(chunk, 11, (ushort)totalChunks);
                Buffer.BlockCopy(fullWire, offset, chunk, ChunkHeaderBytes, len);
                SendRawP2P(targetPuid, chunk, chunk.Length, ChannelReliable, EosNative.ReliabilityReliableOrdered);
            }
        }

        private void SendRawP2P(IntPtr targetPuid, byte[] data, int length, byte channel, int reliability)
        {
            if (_p2pHandle == IntPtr.Zero || _localPuid == IntPtr.Zero || targetPuid == IntPtr.Zero || length <= 0) return;

            GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                EosNative.SendPacketOptions opts = new EosNative.SendPacketOptions();
                opts.ApiVersion = EosNative.SENDPACKET_API_LATEST;
                opts.LocalUserId = _localPuid;
                opts.RemoteUserId = targetPuid;
                opts.SocketId = _socketIdMem;
                opts.Channel = channel;
                opts.DataLengthBytes = (uint)length;
                opts.Data = pin.AddrOfPinnedObject();
                opts.AllowDelayedDelivery = 1;
                opts.Reliability = reliability;
                opts.DisableAutoAcceptConnection = 0;
                EosNative.EOS_P2P_SendPacket(_p2pHandle, ref opts);
            }
            finally
            {
                pin.Free();
            }
        }

        private void PollIncomingP2PPackets()
        {
            int guard = 0;
            while (guard++ < 1024)
            {
                EosNative.GetNextReceivedPacketSizeOptions szOpts = new EosNative.GetNextReceivedPacketSizeOptions();
                szOpts.ApiVersion = EosNative.GETNEXTRECEIVEDPACKETSIZE_API_LATEST;
                szOpts.LocalUserId = _localPuid;
                szOpts.RequestedChannel = IntPtr.Zero; // any channel

                uint nextSize;
                int szRes = EosNative.EOS_P2P_GetNextReceivedPacketSize(_p2pHandle, ref szOpts, out nextSize);
                if (szRes != EosNative.ResultSuccess || nextSize == 0) break;

                EosNative.ReceivePacketOptions rOpts = new EosNative.ReceivePacketOptions();
                rOpts.ApiVersion = EosNative.RECEIVEPACKET_API_LATEST;
                rOpts.LocalUserId = _localPuid;
                rOpts.MaxDataSizeBytes = (uint)EosNative.MAX_PACKET_SIZE;
                rOpts.RequestedChannel = IntPtr.Zero;

                IntPtr senderPuid;
                byte channel;
                uint bytesWritten;
                int rRes = EosNative.EOS_P2P_ReceivePacket(_p2pHandle, ref rOpts, out senderPuid, _recvSocketIdMem, out channel, _recvDataMem, out bytesWritten);
                if (rRes != EosNative.ResultSuccess || bytesWritten == 0) break;

                int copyLen = (int)Math.Min(bytesWritten, (uint)_recvManagedBuf.Length);
                Marshal.Copy(_recvDataMem, _recvManagedBuf, 0, copyLen);
                HandleRawEosFrame(senderPuid, _recvManagedBuf, copyLen);
            }
        }

        private void HandleRawEosFrame(IntPtr senderPuid, byte[] data, int length)
        {
            if (senderPuid == IntPtr.Zero || length < 1) return;
            byte frameType = data[0];

            if (Role == NetworkRole.Host)
            {
                if (!IsLobbyMember(senderPuid)) return;

                if (frameType == FrameHello)
                {
                    EnsureHostPeerRegistered(senderPuid);
                    return;
                }

                string senderKey = EosNative.ProductUserIdToString(senderPuid);
                int peerId;
                if (!_puidStrToPeerId.TryGetValue(senderKey, out peerId))
                {
                    if (frameType == FrameBye) return;
                    peerId = EnsureHostPeerRegistered(senderPuid);
                }

                if (frameType == FrameBye)
                {
                    RemoveHostPeer(senderKey, peerId, senderPuid);
                    return;
                }

                ProcessDataFrame(senderKey, peerId, frameType, data, length);
            }
            else if (Role == NetworkRole.Client)
            {
                if (_waitingForMigratedHost || senderPuid != _hostPuid) return;

                if (frameType == FrameBye)
                {
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.HostMigrated,
                        PeerId = 0,
                        Message = "El Host cerro la sesion EOS."
                    });
                    return;
                }

                string senderKey = EosNative.ProductUserIdToString(senderPuid);
                ProcessDataFrame(senderKey, 0, frameType, data, length);
            }
        }

        private void ProcessDataFrame(string senderKey, int peerId, byte frameType, byte[] data, int length)
        {
            if (frameType == FrameSingle)
            {
                if (length < 2) return;
                PacketType pType = (PacketType)data[1];
                int payloadLen = length - 2;
                byte[] payload = new byte[payloadLen];
                if (payloadLen > 0) Buffer.BlockCopy(data, 2, payload, 0, payloadLen);
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.PacketReceived,
                    PeerId = peerId,
                    Packet = new NetPacket(pType, peerId, payload)
                });
            }
            else if (frameType == FrameChunk)
            {
                if (length < ChunkHeaderBytes) return;
                int msgId = ReadInt32LE(data, 1);
                int totalLen = ReadInt32LE(data, 5);
                int chunkIdx = ReadUInt16LE(data, 9);
                int totalChunks = ReadUInt16LE(data, 11);

                if (totalLen <= 0 || totalLen > MaxPacketBytes || totalChunks <= 0 || chunkIdx >= totalChunks) return;

                string key = senderKey + ":" + msgId;
                ChunkAssembly asm;
                if (!_reassembly.TryGetValue(key, out asm))
                {
                    asm = new ChunkAssembly
                    {
                        TotalLen = totalLen,
                        TotalChunks = totalChunks,
                        ReceivedChunks = 0,
                        Buffer = new byte[totalLen],
                        Seen = new bool[totalChunks],
                        CreatedAt = Time.realtimeSinceStartup
                    };
                    _reassembly[key] = asm;
                }

                if (chunkIdx < asm.Seen.Length && !asm.Seen[chunkIdx])
                {
                    int destOffset = chunkIdx * MaxChunkBytes;
                    int sliceLen = length - ChunkHeaderBytes;
                    if (destOffset + sliceLen > asm.TotalLen)
                    {
                        _reassembly.Remove(key);
                        return;
                    }
                    Buffer.BlockCopy(data, ChunkHeaderBytes, asm.Buffer, destOffset, sliceLen);
                    asm.Seen[chunkIdx] = true;
                    asm.ReceivedChunks++;

                    if (asm.ReceivedChunks == asm.TotalChunks)
                    {
                        _reassembly.Remove(key);
                        if (asm.Buffer.Length >= 1)
                        {
                            PacketType pType = (PacketType)asm.Buffer[0];
                            int payloadLen = asm.Buffer.Length - 1;
                            byte[] payload = new byte[payloadLen];
                            if (payloadLen > 0) Buffer.BlockCopy(asm.Buffer, 1, payload, 0, payloadLen);
                            _events.Enqueue(new TransportEvent
                            {
                                Kind = TransportEvent.EventKind.PacketReceived,
                                PeerId = peerId,
                                Packet = new NetPacket(pType, peerId, payload)
                            });
                        }
                    }
                }
            }
        }

        private int EnsureHostPeerRegistered(IntPtr remotePuid)
        {
            string key = EosNative.ProductUserIdToString(remotePuid);
            int existing;
            if (_puidStrToPeerId.TryGetValue(key, out existing))
            {
                return existing;
            }
            int peerId = _nextPeerId++;
            _puidStrToPeerId[key] = peerId;
            _peerIdToPuid[peerId] = remotePuid;
            _events.Enqueue(new TransportEvent
            {
                Kind = TransportEvent.EventKind.PeerConnected,
                PeerId = peerId
            });
            return peerId;
        }

        private void RemoveHostPeer(string key, int peerId, IntPtr puid)
        {
            _puidStrToPeerId.Remove(key);
            _peerIdToPuid.Remove(peerId);
            CloseP2PWith(puid);
            _events.Enqueue(new TransportEvent
            {
                Kind = TransportEvent.EventKind.PeerDisconnected,
                PeerId = peerId
            });
        }

        private static string GenerateRoomCode()
        {
            System.Random rng = new System.Random(Guid.NewGuid().GetHashCode());
            char[] c = new char[6];
            for (int i = 0; i < 6; i++)
            {
                c[i] = CodeAlphabet[rng.Next(CodeAlphabet.Length)];
            }
            return new string(c);
        }

        private static string NormalizeCode(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            string s = input.Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "");
            if (s.StartsWith("SRMP") && s.Length >= 8)
            {
                s = s.Substring(4);
            }
            return s;
        }

        private static string BuildLobbyId(string code)
        {
            return "SRMP-" + NormalizeCode(code);
        }

        private static void WriteInt32LE(byte[] buf, int offset, int val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 16) & 0xFF);
            buf[offset + 3] = (byte)((val >> 24) & 0xFF);
        }

        private static int ReadInt32LE(byte[] buf, int offset)
        {
            return buf[offset]
                | (buf[offset + 1] << 8)
                | (buf[offset + 2] << 16)
                | (buf[offset + 3] << 24);
        }

        private static void WriteUInt16LE(byte[] buf, int offset, ushort val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
        }

        private static int ReadUInt16LE(byte[] buf, int offset)
        {
            return buf[offset] | (buf[offset + 1] << 8);
        }
    }
}
