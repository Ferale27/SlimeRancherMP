using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace SlimeRancherMP.Net
{
    /// <summary>
    /// Thread-safe TCP length-prefixed ITransport for Host and Client modes (LAN / direct IP).
    /// Background threads push events into a synchronized queue drained on Unity's Update thread.
    /// </summary>
    public sealed class NetworkTransport : ITransport
    {
        private sealed class PeerConnection
        {
            public int PeerId;
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly object WriteLock = new object();
            private int _closedFlag;
            public bool Closed { get { return Interlocked.CompareExchange(ref _closedFlag, 0, 0) != 0; } }
            public bool TryMarkClosed() { return Interlocked.Exchange(ref _closedFlag, 1) == 0; }
        }

        private readonly object _eventLock = new object();
        private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();

        private readonly object _peersLock = new object();
        private readonly Dictionary<int, PeerConnection> _peers = new Dictionary<int, PeerConnection>();
        private readonly List<PeerConnection> _broadcastSnapshot = new List<PeerConnection>(8);
        private int _nextPeerId = 1;

        private TcpListener _listener;
        private Thread _acceptThread;

        private PeerConnection _clientConn;
        private Thread _clientReadThread;

        private volatile bool _isRunning;
        public NetworkRole Role { get; private set; }
        public bool IsRunning { get { return _isRunning; } }

        public bool StartHost(int port, out string error)
        {
            Stop();
            error = null;
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
                Role = NetworkRole.Host;
                _isRunning = true;

                _acceptThread = new Thread(AcceptLoop);
                _acceptThread.IsBackground = true;
                _acceptThread.Name = "SRMP_HostAccept";
                _acceptThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Stop();
                return false;
            }
        }

        public bool ConnectClient(string host, int port, out string error)
        {
            Stop();
            error = null;
            try
            {
                TcpClient client = new TcpClient();
                client.NoDelay = true;
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                {
                    try { client.Close(); } catch { }
                    error = "Tiempo de espera agotado (5s).";
                    return false;
                }
                client.EndConnect(ar);

                _clientConn = new PeerConnection
                {
                    PeerId = 0,
                    Client = client,
                    Stream = client.GetStream()
                };

                Role = NetworkRole.Client;
                _isRunning = true;

                EnqueueEvent(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientConnected,
                    PeerId = 0
                });

                _clientReadThread = new Thread(delegate () { ReadLoop(_clientConn, false); });
                _clientReadThread.IsBackground = true;
                _clientReadThread.Name = "SRMP_ClientRead";
                _clientReadThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            _isRunning = false;
            NetworkRole prevRole = Role;
            Role = NetworkRole.Offline;

            if (_listener != null)
            {
                try { _listener.Stop(); } catch { }
                _listener = null;
            }

            if (_clientConn != null)
            {
                CloseConnection(_clientConn);
                _clientConn = null;
            }

            lock (_peersLock)
            {
                foreach (PeerConnection peer in _peers.Values)
                {
                    CloseConnection(peer);
                }
                _peers.Clear();
            }

            if (prevRole != NetworkRole.Offline)
            {
                lock (_eventLock)
                {
                    _events.Clear();
                }
            }
        }

        public void SendToServer(PacketType type, byte[] payload, bool reliable)
        {
            if (!_isRunning || Role != NetworkRole.Client || _clientConn == null) return;
            SendRaw(_clientConn, NetPacket.Frame(type, payload), false);
        }

        public void SendToPeer(int peerId, PacketType type, byte[] payload, bool reliable)
        {
            if (!_isRunning || Role != NetworkRole.Host) return;
            PeerConnection peer;
            lock (_peersLock)
            {
                if (!_peers.TryGetValue(peerId, out peer)) return;
            }
            SendRaw(peer, NetPacket.Frame(type, payload), true);
        }

        public void Broadcast(PacketType type, byte[] payload, int exceptPeerId, bool reliable)
        {
            if (!_isRunning || Role != NetworkRole.Host) return;
            byte[] framed = NetPacket.Frame(type, payload);
            _broadcastSnapshot.Clear();
            lock (_peersLock)
            {
                foreach (PeerConnection p in _peers.Values)
                {
                    if (p.PeerId != exceptPeerId) _broadcastSnapshot.Add(p);
                }
            }
            for (int i = 0; i < _broadcastSnapshot.Count; i++)
            {
                SendRaw(_broadcastSnapshot[i], framed, true);
            }
            _broadcastSnapshot.Clear();
        }

        public void DisconnectPeer(int peerId)
        {
            PeerConnection peer;
            lock (_peersLock)
            {
                if (!_peers.TryGetValue(peerId, out peer)) return;
            }
            HandleDisconnect(peer, true);
        }

        public void DrainEvents(List<TransportEvent> output)
        {
            output.Clear();
            lock (_eventLock)
            {
                while (_events.Count > 0)
                {
                    output.Add(_events.Dequeue());
                }
            }
        }

        private void AcceptLoop()
        {
            while (_isRunning && _listener != null)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    int peerId = Interlocked.Increment(ref _nextPeerId);
                    PeerConnection conn = new PeerConnection
                    {
                        PeerId = peerId,
                        Client = client,
                        Stream = client.GetStream()
                    };

                    lock (_peersLock)
                    {
                        _peers[peerId] = conn;
                    }

                    EnqueueEvent(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.PeerConnected,
                        PeerId = peerId
                    });

                    Thread readThread = new Thread(delegate () { ReadLoop(conn, true); });
                    readThread.IsBackground = true;
                    readThread.Name = "SRMP_PeerRead_" + peerId;
                    readThread.Start();
                }
                catch (SocketException)
                {
                    if (!_isRunning) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_isRunning)
                    {
                        EnqueueEvent(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.Error,
                            Message = "AcceptLoop: " + ex.Message
                        });
                    }
                }
            }
        }

        private void ReadLoop(PeerConnection conn, bool isHostPeer)
        {
            byte[] lenBuf = new byte[4];
            try
            {
                while (_isRunning && !conn.Closed)
                {
                    if (!ReadExact(conn.Stream, lenBuf, 4)) break;
                    int bodyLen = BitConverter.ToInt32(lenBuf, 0);
                    if (bodyLen < 1 || bodyLen > NetPacket.MaxPacketBytes)
                    {
                        EnqueueEvent(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.Error,
                            PeerId = conn.PeerId,
                            Message = "Paquete invalido (" + bodyLen + " bytes)."
                        });
                        break;
                    }

                    byte[] body = new byte[bodyLen];
                    if (!ReadExact(conn.Stream, body, bodyLen)) break;

                    PacketType type = (PacketType)body[0];
                    byte[] payload = new byte[bodyLen - 1];
                    if (payload.Length > 0)
                    {
                        Buffer.BlockCopy(body, 1, payload, 0, payload.Length);
                    }

                    EnqueueEvent(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.PacketReceived,
                        PeerId = conn.PeerId,
                        Packet = new NetPacket(type, conn.PeerId, payload)
                    });
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                if (_isRunning && !conn.Closed)
                {
                    EnqueueEvent(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.Error,
                        PeerId = conn.PeerId,
                        Message = ex.Message
                    });
                }
            }
            finally
            {
                HandleDisconnect(conn, isHostPeer);
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        private void SendRaw(PeerConnection conn, byte[] framed, bool isHostPeer)
        {
            if (conn == null || conn.Closed) return;
            try
            {
                lock (conn.WriteLock)
                {
                    if (conn.Closed) return;
                    conn.Stream.Write(framed, 0, framed.Length);
                }
            }
            catch
            {
                HandleDisconnect(conn, isHostPeer);
            }
        }

        private void HandleDisconnect(PeerConnection conn, bool isHostPeer)
        {
            if (conn == null || !conn.TryMarkClosed()) return;
            CloseConnection(conn);

            if (isHostPeer)
            {
                lock (_peersLock)
                {
                    _peers.Remove(conn.PeerId);
                }
                if (_isRunning)
                {
                    EnqueueEvent(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.PeerDisconnected,
                        PeerId = conn.PeerId
                    });
                }
            }
            else
            {
                if (_isRunning)
                {
                    _isRunning = false;
                    Role = NetworkRole.Offline;
                    EnqueueEvent(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.ClientDisconnected,
                        PeerId = 0,
                        Message = "Conexion cerrada por el host."
                    });
                }
            }
        }

        private static void CloseConnection(PeerConnection conn)
        {
            conn.TryMarkClosed();
            try { if (conn.Stream != null) conn.Stream.Close(); } catch { }
            try { if (conn.Client != null) conn.Client.Close(); } catch { }
        }

        private void EnqueueEvent(TransportEvent ev)
        {
            lock (_eventLock)
            {
                _events.Enqueue(ev);
            }
        }
    }
}
