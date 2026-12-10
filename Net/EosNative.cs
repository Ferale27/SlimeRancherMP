using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SlimeRancherMP.Net
{
    /// <summary>
    /// Lean C# 5.0 P/Invoke bindings for Epic Online Services SDK v1.20.1.2 (EOSSDK-Win64-Shipping.dll).
    /// Covers only Platform, Connect (DeviceID anonymous login), Lobby (JoinById), and P2P (with free Relay).
    /// Struct layouts and API_LATEST constants match EOS-SDK-CSharp-61032899-Release-v1.20.1.2 exactly.
    /// </summary>
    internal static class EosNative
    {
        public const string DllName = "EOSSDK-Win64-Shipping.dll";

        // API_LATEST constants from EOS SDK v1.20.1.2
        public const int INITIALIZE_API_LATEST = 5;
        public const int OPTIONS_API_LATEST = 15;
        public const int CREATEDEVICEID_API_LATEST = 1;
        public const int CREDENTIALS_API_LATEST = 1;
        public const int LOGIN_API_LATEST = 2;
        public const int USERLOGININFO_API_LATEST = 2;
        public const int CREATELOBBY_API_LATEST = 10;
        public const int JOINLOBBYBYID_API_LATEST = 3;
        public const int LEAVELOBBY_API_LATEST = 1;
        public const int DESTROYLOBBY_API_LATEST = 1;
        public const int COPYLOBBYDETAILSHANDLE_API_LATEST = 1;
        public const int LOBBYDETAILS_GETLOBBYOWNER_API_LATEST = 1;
        public const int LOBBYDETAILS_GETMEMBERCOUNT_API_LATEST = 1;
        public const int LOBBYDETAILS_GETMEMBERBYINDEX_API_LATEST = 1;
        public const int ADDNOTIFYLOBBYMEMBERSTATUSRECEIVED_API_LATEST = 1;
        public const int SOCKETID_API_LATEST = 1;
        public const int SOCKETID_SOCKETNAME_SIZE = 33;
        public const int SENDPACKET_API_LATEST = 3;
        public const int GETNEXTRECEIVEDPACKETSIZE_API_LATEST = 2;
        public const int RECEIVEPACKET_API_LATEST = 2;
        public const int ACCEPTCONNECTION_API_LATEST = 1;
        public const int CLOSECONNECTION_API_LATEST = 1;
        public const int SETRELAYCONTROL_API_LATEST = 1;
        public const int ADDNOTIFYPEERCONNECTIONREQUEST_API_LATEST = 1;
        public const int ADDNOTIFYPEERCONNECTIONCLOSED_API_LATEST = 1;
        public const int MAX_PACKET_SIZE = 1170;

        // EOS_EResult values
        public const int ResultSuccess = 0;
        public const int ResultNoConnection = 1;
        public const int ResultInvalidAuth = 4;
        public const int ResultInvalidParameters = 10;
        public const int ResultAlreadyConfigured = 15;
        public const int ResultNotFound = 18;
        public const int ResultDuplicateNotAllowed = 24;

        // PlatformFlags
        public const ulong PlatformFlagDisableOverlay = 0x00002UL;
        public const ulong PlatformFlagDisableSocialOverlay = 0x00004UL;

        // ExternalCredentialType
        public const int ExternalCredentialDeviceIdAccessToken = 10;

        // LobbyPermissionLevel
        public const int LobbyPermissionPublicAdvertised = 0;

        // LobbyMemberStatus
        public const int LobbyMemberStatusJoined = 0;
        public const int LobbyMemberStatusLeft = 1;
        public const int LobbyMemberStatusDisconnected = 2;
        public const int LobbyMemberStatusKicked = 3;
        public const int LobbyMemberStatusPromoted = 4;
        public const int LobbyMemberStatusClosed = 5;

        // PacketReliability
        public const int ReliabilityUnreliableUnordered = 0;
        public const int ReliabilityReliableUnordered = 1;
        public const int ReliabilityReliableOrdered = 2;

        // RelayControl
        public const int RelayControlNoRelays = 0;
        public const int RelayControlAllowRelays = 1;
        public const int RelayControlForceRelays = 2;

        private static bool _loadAttempted;
        private static bool _dllLoaded;
        private static string _loadError = "";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        public static string LastLoadError { get { return _loadError; } }

        public static bool TryEnsureLoaded()
        {
            if (_dllLoaded) return true;
            if (_loadAttempted) return false;
            _loadAttempted = true;

            try
            {
                if (IntPtr.Size != 8)
                {
                    _loadError = "EOS requiere Windows 64-bit.";
                    return false;
                }

                string asmDir = "";
                try
                {
                    string loc = typeof(EosNative).Assembly.Location;
                    if (!string.IsNullOrEmpty(loc)) asmDir = Path.GetDirectoryName(loc);
                }
                catch { }

                string[] searchPaths = new string[]
                {
                    !string.IsNullOrEmpty(asmDir) ? Path.Combine(asmDir, DllName) : "",
                    Path.Combine(BepInEx.Paths.PluginPath, DllName),
                    Path.Combine(Path.Combine(BepInEx.Paths.BepInExRootPath, "scripts"), DllName),
                    Path.Combine(BepInEx.Paths.GameRootPath, DllName)
                };

                for (int i = 0; i < searchPaths.Length; i++)
                {
                    string p = searchPaths[i];
                    if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
                    IntPtr h = LoadLibraryW(p);
                    if (h != IntPtr.Zero)
                    {
                        _dllLoaded = true;
                        _loadError = "";
                        Plugin.Log.LogInfo("[SRMP] EOSSDK-Win64-Shipping.dll cargado desde: " + p);
                        return true;
                    }
                }

                // Final attempt via standard DLL search path
                IntPtr defH = LoadLibraryW(DllName);
                if (defH != IntPtr.Zero)
                {
                    _dllLoaded = true;
                    _loadError = "";
                    return true;
                }

                _loadError = "No se encontro EOSSDK-Win64-Shipping.dll en BepInEx\\plugins.";
                return false;
            }
            catch (Exception ex)
            {
                _loadError = ex.Message;
                return false;
            }
        }

        // --- UTF-8 Unmanaged String Helpers ---

        public static IntPtr AllocUtf8(string value)
        {
            if (value == null) return IntPtr.Zero;
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            if (bytes.Length > 0) Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }

        public static void FreePtr(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
                ptr = IntPtr.Zero;
            }
        }

        public static string PtrToUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return string.Empty;
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0 && len < 4096) len++;
            if (len == 0) return string.Empty;
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        public static string ProductUserIdToString(IntPtr puid)
        {
            if (puid == IntPtr.Zero) return string.Empty;
            int len = 64;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                int res = EOS_ProductUserId_ToString(puid, buf, ref len);
                if (res == ResultSuccess)
                {
                    return PtrToUtf8(buf);
                }
                return puid.ToInt64().ToString();
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        // --- Exact v1.20.1.2 Structs (Pack = 8 on x64) ---

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct InitializeOptions
        {
            public int ApiVersion;
            public IntPtr AllocateMemoryFunction;
            public IntPtr ReallocateMemoryFunction;
            public IntPtr ReleaseMemoryFunction;
            public IntPtr ProductName;
            public IntPtr ProductVersion;
            public IntPtr Reserved;
            public IntPtr SystemInitializeOptions;
            public IntPtr OverrideThreadAffinity;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct ClientCredentials
        {
            public IntPtr ClientId;
            public IntPtr ClientSecret;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct PlatformOptions
        {
            public int ApiVersion;
            public IntPtr Reserved;
            public IntPtr ProductId;
            public IntPtr SandboxId;
            public ClientCredentials ClientCredentials;
            public int IsServer;
            public IntPtr EncryptionKey;
            public IntPtr OverrideCountryCode;
            public IntPtr OverrideLocaleCode;
            public IntPtr DeploymentId;
            public ulong Flags;
            public IntPtr CacheDirectory;
            public uint TickBudgetInMilliseconds;
            public IntPtr RTCOptions;
            public IntPtr IntegratedPlatformOptionsContainerHandle;
            public IntPtr SystemSpecificOptions;
            public IntPtr TaskNetworkTimeoutSeconds;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct CreateDeviceIdOptions
        {
            public int ApiVersion;
            public IntPtr DeviceModel;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct CreateDeviceIdCallbackInfo
        {
            public int ResultCode;
            public IntPtr ClientData;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct ConnectCredentials
        {
            public int ApiVersion;
            public IntPtr Token;
            public int Type;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct UserLoginInfo
        {
            public int ApiVersion;
            public IntPtr DisplayName;
            public IntPtr NsaIdToken;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct ConnectLoginOptions
        {
            public int ApiVersion;
            public IntPtr Credentials;
            public IntPtr UserLoginInfo;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct ConnectLoginCallbackInfo
        {
            public int ResultCode;
            public IntPtr ClientData;
            public IntPtr LocalUserId;
            public IntPtr ContinuanceToken;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct CreateLobbyOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public uint MaxLobbyMembers;
            public int PermissionLevel;
            public int PresenceEnabled;
            public int AllowInvites;
            public IntPtr BucketId;
            public int DisableHostMigration;
            public int EnableRTCRoom;
            public IntPtr LocalRTCOptions;
            public IntPtr LobbyId;
            public int EnableJoinById;
            public int RejoinAfterKickRequiresInvite;
            public IntPtr AllowedPlatformIds;
            public uint AllowedPlatformIdsCount;
            public int CrossplayOptOut;
            public int RTCRoomJoinActionType;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct CreateLobbyCallbackInfo
        {
            public int ResultCode;
            public IntPtr ClientData;
            public IntPtr LobbyId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct JoinLobbyByIdOptions
        {
            public int ApiVersion;
            public IntPtr LobbyId;
            public IntPtr LocalUserId;
            public int PresenceEnabled;
            public IntPtr LocalRTCOptions;
            public int CrossplayOptOut;
            public int RTCRoomJoinActionType;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct JoinLobbyByIdCallbackInfo
        {
            public int ResultCode;
            public IntPtr ClientData;
            public IntPtr LobbyId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct LeaveLobbyOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr LobbyId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct LeaveLobbyCallbackInfo
        {
            public int ResultCode;
            public IntPtr ClientData;
            public IntPtr LobbyId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct DestroyLobbyOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr LobbyId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct DestroyLobbyCallbackInfo
        {
            public int ResultCode;
            public IntPtr ClientData;
            public IntPtr LobbyId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct CopyLobbyDetailsHandleOptions
        {
            public int ApiVersion;
            public IntPtr LobbyId;
            public IntPtr LocalUserId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct LobbyDetailsGetLobbyOwnerOptions
        {
            public int ApiVersion;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct LobbyDetailsGetMemberCountOptions
        {
            public int ApiVersion;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct LobbyDetailsGetMemberByIndexOptions
        {
            public int ApiVersion;
            public uint MemberIndex;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct AddNotifyLobbyMemberStatusReceivedOptions
        {
            public int ApiVersion;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct LobbyMemberStatusReceivedCallbackInfo
        {
            public IntPtr ClientData;
            public IntPtr LobbyId;
            public IntPtr TargetUserId;
            public int CurrentStatus;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct SendPacketOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr RemoteUserId;
            public IntPtr SocketId;
            public byte Channel;
            public uint DataLengthBytes;
            public IntPtr Data;
            public int AllowDelayedDelivery;
            public int Reliability;
            public int DisableAutoAcceptConnection;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct GetNextReceivedPacketSizeOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr RequestedChannel;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct ReceivePacketOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public uint MaxDataSizeBytes;
            public IntPtr RequestedChannel;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct AcceptConnectionOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr RemoteUserId;
            public IntPtr SocketId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct CloseConnectionOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr RemoteUserId;
            public IntPtr SocketId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct SetRelayControlOptions
        {
            public int ApiVersion;
            public int RelayControl;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct AddNotifyPeerConnectionRequestOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr SocketId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct OnIncomingConnectionRequestInfo
        {
            public IntPtr ClientData;
            public IntPtr LocalUserId;
            public IntPtr RemoteUserId;
            public IntPtr SocketId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct AddNotifyPeerConnectionClosedOptions
        {
            public int ApiVersion;
            public IntPtr LocalUserId;
            public IntPtr SocketId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        public struct OnRemoteConnectionClosedInfo
        {
            public IntPtr ClientData;
            public IntPtr LocalUserId;
            public IntPtr RemoteUserId;
            public IntPtr SocketId;
            public int Reason;
        }

        // --- Callback Delegates ---

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnCreateDeviceIdCallback(ref CreateDeviceIdCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnConnectLoginCallback(ref ConnectLoginCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnCreateLobbyCallback(ref CreateLobbyCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnJoinLobbyByIdCallback(ref JoinLobbyByIdCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnLeaveLobbyCallback(ref LeaveLobbyCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnDestroyLobbyCallback(ref DestroyLobbyCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnLobbyMemberStatusCallback(ref LobbyMemberStatusReceivedCallbackInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnIncomingConnectionRequestCallback(ref OnIncomingConnectionRequestInfo data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnRemoteConnectionClosedCallback(ref OnRemoteConnectionClosedInfo data);

        // --- Native Entry Points ---

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_Initialize(ref InitializeOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr EOS_Platform_Create(ref PlatformOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Platform_Tick(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Platform_Release(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr EOS_Platform_GetConnectInterface(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr EOS_Platform_GetLobbyInterface(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr EOS_Platform_GetP2PInterface(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Connect_CreateDeviceId(IntPtr handle, ref CreateDeviceIdOptions options, IntPtr clientData, OnCreateDeviceIdCallback completionDelegate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Connect_Login(IntPtr handle, ref ConnectLoginOptions options, IntPtr clientData, OnConnectLoginCallback completionDelegate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_ProductUserId_ToString(IntPtr accountId, IntPtr outBuffer, ref int inOutBufferLength);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_ProductUserId_IsValid(IntPtr accountId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Lobby_CreateLobby(IntPtr handle, ref CreateLobbyOptions options, IntPtr clientData, OnCreateLobbyCallback completionDelegate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Lobby_JoinLobbyById(IntPtr handle, ref JoinLobbyByIdOptions options, IntPtr clientData, OnJoinLobbyByIdCallback completionDelegate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Lobby_LeaveLobby(IntPtr handle, ref LeaveLobbyOptions options, IntPtr clientData, OnLeaveLobbyCallback completionDelegate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Lobby_DestroyLobby(IntPtr handle, ref DestroyLobbyOptions options, IntPtr clientData, OnDestroyLobbyCallback completionDelegate);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_Lobby_CopyLobbyDetailsHandle(IntPtr handle, ref CopyLobbyDetailsHandleOptions options, out IntPtr outLobbyDetailsHandle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr EOS_LobbyDetails_GetLobbyOwner(IntPtr handle, ref LobbyDetailsGetLobbyOwnerOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint EOS_LobbyDetails_GetMemberCount(IntPtr handle, ref LobbyDetailsGetMemberCountOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr EOS_LobbyDetails_GetMemberByIndex(IntPtr handle, ref LobbyDetailsGetMemberByIndexOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_LobbyDetails_Release(IntPtr lobbyHandle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong EOS_Lobby_AddNotifyLobbyMemberStatusReceived(IntPtr handle, ref AddNotifyLobbyMemberStatusReceivedOptions options, IntPtr clientData, OnLobbyMemberStatusCallback notificationFn);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_Lobby_RemoveNotifyLobbyMemberStatusReceived(IntPtr handle, ulong inId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_P2P_SendPacket(IntPtr handle, ref SendPacketOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_P2P_GetNextReceivedPacketSize(IntPtr handle, ref GetNextReceivedPacketSizeOptions options, out uint outPacketSizeBytes);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_P2P_ReceivePacket(IntPtr handle, ref ReceivePacketOptions options, out IntPtr outPeerId, IntPtr outSocketId, out byte outChannel, IntPtr outData, out uint outBytesWritten);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_P2P_AcceptConnection(IntPtr handle, ref AcceptConnectionOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_P2P_CloseConnection(IntPtr handle, ref CloseConnectionOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EOS_P2P_SetRelayControl(IntPtr handle, ref SetRelayControlOptions options);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong EOS_P2P_AddNotifyPeerConnectionRequest(IntPtr handle, ref AddNotifyPeerConnectionRequestOptions options, IntPtr clientData, OnIncomingConnectionRequestCallback connectionRequestHandler);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_P2P_RemoveNotifyPeerConnectionRequest(IntPtr handle, ulong notificationId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong EOS_P2P_AddNotifyPeerConnectionClosed(IntPtr handle, ref AddNotifyPeerConnectionClosedOptions options, IntPtr clientData, OnRemoteConnectionClosedCallback connectionClosedHandler);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void EOS_P2P_RemoveNotifyPeerConnectionClosed(IntPtr handle, ulong notificationId);
    }
}
