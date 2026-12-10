using System;
using System.Collections.Generic;

namespace SlimeRancherMP.Core
{
    public sealed class AuthorityMember
    {
        public int PeerId;
        public string PlayerUuid;
        public string Name;
        public int JoinSeq;
    }

    /// <summary>
    /// Decouples current network simulation authority ("who arbitrates right now")
    /// from persistent world/player ownership ("la partida no es de nadie").
    /// </summary>
    public static class SessionAuthority
    {
        private static readonly List<AuthorityMember> _members = new List<AuthorityMember>();

        public static bool IsSessionActive { get; private set; }
        public static string AuthorityPlayerUuid { get; private set; }
        public static int LocalJoinSeq { get; private set; }
        public static int NextJoinSeq { get; private set; }
        private static bool _isTransportClient;

        static SessionAuthority()
        {
            Reset();
        }

        public static bool IsLocalAuthority
        {
            get
            {
                return IsSessionActive
                    && !_isTransportClient
                    && !string.IsNullOrEmpty(AuthorityPlayerUuid)
                    && AuthorityPlayerUuid == SessionIdentity.LocalPlayerUuid;
            }
        }

        public static bool IsClientMode
        {
            get { return IsSessionActive && !IsLocalAuthority; }
        }

        public static bool HasAuthorityOver(string instanceId)
        {
            if (!IsSessionActive) return true;
            // Layer 1 & 2: single session authority arbitrates all instances.
            // Layer 3 will allow per-ranch or delegated sub-authority here.
            return IsLocalAuthority;
        }

        public static void BeginAsHost(WorldMetadata worldMeta, string hostName)
        {
            Reset();
            IsSessionActive = true;
            _isTransportClient = false;
            SessionIdentity.CurrentWorld = worldMeta ?? WorldMetadata.CreateNew(false);
            SessionIdentity.LocalInstanceId = SessionIdentity.WorldInstanceId;
            AuthorityPlayerUuid = SessionIdentity.LocalPlayerUuid;
            LocalJoinSeq = 1;
            NextJoinSeq = 2;

            RegisterMember(0, SessionIdentity.LocalPlayerUuid, hostName, 1);
        }

        public static void BeginAsClient(string worldUuid, int saveVersion, string authorityPlayerUuid, int localJoinSeq, string localName)
        {
            Reset();
            IsSessionActive = true;
            _isTransportClient = true;

            WorldMetadata meta = new WorldMetadata();
            meta.WorldUUID = worldUuid ?? string.Empty;
            meta.SaveVersion = saveVersion;
            SessionIdentity.CurrentWorld = meta;
            SessionIdentity.LocalInstanceId = SessionIdentity.WorldInstanceId;

            AuthorityPlayerUuid = authorityPlayerUuid ?? string.Empty;
            LocalJoinSeq = localJoinSeq;
            NextJoinSeq = localJoinSeq + 1;

            RegisterMember(0, SessionIdentity.LocalPlayerUuid, localName, localJoinSeq);
        }

        public static int AllocateJoinSeq()
        {
            int seq = NextJoinSeq;
            NextJoinSeq++;
            return seq;
        }

        public static void RegisterMember(int peerId, string playerUuid, string name, int joinSeq)
        {
            if (string.IsNullOrEmpty(playerUuid)) return;
            for (int i = 0; i < _members.Count; i++)
            {
                if (_members[i].PlayerUuid == playerUuid)
                {
                    _members[i].PeerId = peerId;
                    _members[i].Name = name;
                    if (joinSeq > 0)
                    {
                        _members[i].JoinSeq = joinSeq;
                        if (joinSeq >= NextJoinSeq) NextJoinSeq = joinSeq + 1;
                    }
                    SortMembers();
                    return;
                }
            }

            AuthorityMember m = new AuthorityMember();
            m.PeerId = peerId;
            m.PlayerUuid = playerUuid;
            m.Name = name;
            m.JoinSeq = joinSeq > 0 ? joinSeq : NextJoinSeq++;
            if (m.JoinSeq >= NextJoinSeq) NextJoinSeq = m.JoinSeq + 1;
            _members.Add(m);
            SortMembers();
        }

        public static void UnregisterMemberByPeerId(int peerId)
        {
            for (int i = _members.Count - 1; i >= 0; i--)
            {
                if (_members[i].PeerId == peerId && _members[i].PlayerUuid != SessionIdentity.LocalPlayerUuid)
                {
                    _members.RemoveAt(i);
                }
            }
        }

        public static void UnregisterMemberByUuid(string playerUuid)
        {
            if (string.IsNullOrEmpty(playerUuid)) return;
            for (int i = _members.Count - 1; i >= 0; i--)
            {
                if (_members[i].PlayerUuid == playerUuid)
                {
                    _members.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Deterministic backup host candidate (lowest JoinSeq excluding current authority).
        /// Used in Layer 2 host migration.
        /// </summary>
        public static AuthorityMember GetNextAuthorityCandidate()
        {
            for (int i = 0; i < _members.Count; i++)
            {
                if (_members[i].PlayerUuid != AuthorityPlayerUuid)
                {
                    return _members[i];
                }
            }
            return null;
        }

        public static int MemberCount { get { return _members.Count; } }

        /// <summary>
        /// Promotes the local client to authoritative host in-place (for Live Host Migration),
        /// removing the previous authority from the deterministic member list.
        /// </summary>
        public static void PromoteLocalToAuthority(string previousAuthorityUuid)
        {
            if (!string.IsNullOrEmpty(previousAuthorityUuid) && previousAuthorityUuid != SessionIdentity.LocalPlayerUuid)
            {
                UnregisterMemberByUuid(previousAuthorityUuid);
            }
            AuthorityPlayerUuid = SessionIdentity.LocalPlayerUuid;
            _isTransportClient = false;
            IsSessionActive = true;

            int maxSeq = LocalJoinSeq;
            for (int i = 0; i < _members.Count; i++)
            {
                if (_members[i].JoinSeq > maxSeq) maxSeq = _members[i].JoinSeq;
                if (_members[i].PlayerUuid == SessionIdentity.LocalPlayerUuid)
                {
                    _members[i].PeerId = 0;
                }
            }
            NextJoinSeq = Math.Max(NextJoinSeq, maxSeq + 1);
            if (SessionIdentity.CurrentWorld != null)
            {
                SessionIdentity.CurrentWorld.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;
            }
        }

        public static void SetAuthority(string newAuthorityUuid)
        {
            if (!string.IsNullOrEmpty(newAuthorityUuid))
            {
                AuthorityPlayerUuid = newAuthorityUuid;
                _isTransportClient = (AuthorityPlayerUuid != SessionIdentity.LocalPlayerUuid);
                if (SessionIdentity.CurrentWorld != null)
                {
                    SessionIdentity.CurrentWorld.LastHostPlayerUuid = AuthorityPlayerUuid;
                }
            }
        }

        public static void UpdateWorldMetadata(WorldMetadata worldMeta)
        {
            if (worldMeta != null)
            {
                SessionIdentity.CurrentWorld = worldMeta;
            }
        }

        public static string ShortAuthorityId
        {
            get
            {
                if (string.IsNullOrEmpty(AuthorityPlayerUuid)) return "--------";
                return AuthorityPlayerUuid.Length >= 8 ? AuthorityPlayerUuid.Substring(0, 8) : AuthorityPlayerUuid;
            }
        }

        public static void Reset()
        {
            IsSessionActive = false;
            _isTransportClient = false;
            AuthorityPlayerUuid = string.Empty;
            LocalJoinSeq = 0;
            NextJoinSeq = 1;
            _members.Clear();
            SessionIdentity.ResetSessionWorld();
        }

        private static void SortMembers()
        {
            _members.Sort(delegate (AuthorityMember a, AuthorityMember b)
            {
                int cmp = a.JoinSeq.CompareTo(b.JoinSeq);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.PlayerUuid, b.PlayerUuid);
            });
        }
    }
}
