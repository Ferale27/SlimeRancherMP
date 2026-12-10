using System.Collections.Generic;

namespace SlimeRancherMP.Net
{
    public enum NetworkRole
    {
        Offline = 0,
        Host = 1,
        Client = 2
    }

    public struct TransportEvent
    {
        public enum EventKind
        {
            PeerConnected,
            PeerDisconnected,
            PacketReceived,
            ClientConnected,
            ClientDisconnected,
            HostMigrated,
            Error
        }

        public EventKind Kind;
        public int PeerId;
        public NetPacket Packet;
        public string Message;
    }

    /// <summary>
    /// Transport abstraction decoupling session/sync logic from raw sockets.
    /// Allows swapping TCP LAN transport with LiteNetLib (UDP + NAT punchthrough + relay).
    /// </summary>
    public interface ITransport
    {
        NetworkRole Role { get; }
        bool IsRunning { get; }

        bool StartHost(int port, out string error);
        bool ConnectClient(string host, int port, out string error);
        void Stop();

        void SendToServer(PacketType type, byte[] payload, bool reliable);
        void SendToPeer(int peerId, PacketType type, byte[] payload, bool reliable);
        void Broadcast(PacketType type, byte[] payload, int exceptPeerId, bool reliable);
        void DisconnectPeer(int peerId);

        void DrainEvents(List<TransportEvent> output);
    }
}
