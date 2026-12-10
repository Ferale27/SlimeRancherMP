using System;

namespace SlimeRancherMP.Core
{
    /// <summary>
    /// Persistent world metadata decoupled from whichever peer currently hosts.
    /// </summary>
    public sealed class WorldMetadata
    {
        public string WorldUUID;
        public string WorldToken;
        public int SaveVersion;
        public int BaseCloudVersion;
        public bool CloudSyncEnabled;
        public string LastHostPlayerUuid;

        public WorldMetadata()
        {
            WorldUUID = string.Empty;
            WorldToken = string.Empty;
            SaveVersion = 1;
            BaseCloudVersion = 0;
            CloudSyncEnabled = false;
            LastHostPlayerUuid = string.Empty;
        }

        public static WorldMetadata CreateNew(bool cloudEnabled)
        {
            WorldMetadata meta = new WorldMetadata();
            meta.WorldUUID = Guid.NewGuid().ToString("N");
            meta.WorldToken = Guid.NewGuid().ToString("N");
            meta.SaveVersion = 1;
            meta.BaseCloudVersion = 0;
            meta.CloudSyncEnabled = cloudEnabled;
            meta.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;
            return meta;
        }

        public string ShortWorldId
        {
            get
            {
                if (string.IsNullOrEmpty(WorldUUID)) return "--------";
                return WorldUUID.Length >= 8 ? WorldUUID.Substring(0, 8) : WorldUUID;
            }
        }
    }

    /// <summary>
    /// Holds local player persistent identity and current spatial instance tag.
    /// </summary>
    public static class SessionIdentity
    {
        public const string WorldInstanceId = "World";

        private static string _persistedPlayerUuid = string.Empty;
        private static string _localInstanceId = WorldInstanceId;

        public static string LocalPlayerUuid { get; private set; }
        public static string LocalInstanceId
        {
            get { return _localInstanceId; }
            set { _localInstanceId = NormalizeInstanceId(value); }
        }
        public static WorldMetadata CurrentWorld { get; set; }

        static SessionIdentity()
        {
            LocalPlayerUuid = string.Empty;
            _persistedPlayerUuid = string.Empty;
            _localInstanceId = WorldInstanceId;
            CurrentWorld = null;
        }

        public static void Initialize(string persistedPlayerUuid)
        {
            if (string.IsNullOrEmpty(persistedPlayerUuid))
            {
                LocalPlayerUuid = Guid.NewGuid().ToString("N");
            }
            else
            {
                LocalPlayerUuid = persistedPlayerUuid;
            }
            _persistedPlayerUuid = LocalPlayerUuid;
            _localInstanceId = WorldInstanceId;
        }

        public static void SetSessionPlayerUuid(string sessionUuid)
        {
            if (!string.IsNullOrEmpty(sessionUuid))
            {
                LocalPlayerUuid = sessionUuid;
            }
        }

        public static void RestorePersistedPlayerUuid()
        {
            if (!string.IsNullOrEmpty(_persistedPlayerUuid))
            {
                LocalPlayerUuid = _persistedPlayerUuid;
            }
        }

        public static void ResetSessionWorld()
        {
            CurrentWorld = null;
            _localInstanceId = WorldInstanceId;
            RestorePersistedPlayerUuid();
        }

        public static string ShortPlayerId
        {
            get
            {
                if (string.IsNullOrEmpty(LocalPlayerUuid)) return "--------";
                return LocalPlayerUuid.Length >= 8 ? LocalPlayerUuid.Substring(0, 8) : LocalPlayerUuid;
            }
        }

        public static string NormalizeInstanceId(string instanceId)
        {
            return string.IsNullOrEmpty(instanceId) ? WorldInstanceId : instanceId;
        }
    }
}
