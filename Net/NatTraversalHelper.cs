using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SlimeRancherMP.Net
{
    public enum NatMappingType
    {
        Unknown = 0,
        DirectOrUpnp = 1,
        ConePunchable = 2,
        SymmetricStrict = 3
    }

    public sealed class P2PEndpointBundle
    {
        public string ExternalIPv4 = "";
        public int ExternalPort;
        public string LocalIPv4 = "";
        public int LocalPort;
        public string VpnIPv4 = "";
        public string VpnName = "";
        public string GlobalIPv6 = "";
        public NatMappingType NatType = NatMappingType.Unknown;
        public bool UpnpMapped;
        public bool RouterWanIsCgnat;
        public string Diagnosis = "";

        public string EncodeCode()
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write((byte)1); // format version
                byte flags = 0;
                if (UpnpMapped) flags |= 1;
                if (NatType == NatMappingType.ConePunchable) flags |= 2;
                if (NatType == NatMappingType.SymmetricStrict) flags |= 4;
                if (RouterWanIsCgnat) flags |= 8;
                bw.Write(flags);
                bw.Write((ushort)(LocalPort > 0 && LocalPort <= 65535 ? LocalPort : 27015));
                bw.Write((ushort)(ExternalPort > 0 && ExternalPort <= 65535 ? ExternalPort : 0));

                WriteIPv4(bw, ExternalIPv4);
                WriteIPv4(bw, LocalIPv4);
                WriteIPv4(bw, VpnIPv4);
                WriteIPv6(bw, GlobalIPv6);

                byte[] raw = ms.ToArray();
                string b64 = Convert.ToBase64String(raw)
                    .Replace('+', '-')
                    .Replace('/', '_')
                    .TrimEnd('=');
                return "SRMP-" + b64;
            }
        }

        public static bool TryDecodeCode(string code, out P2PEndpointBundle bundle)
        {
            bundle = null;
            if (string.IsNullOrEmpty(code)) return false;
            string s = code.Trim();
            if (s.StartsWith("SRMP-", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(5);
            }
            s = s.Replace(" ", "").Replace("\r", "").Replace("\n", "");
            if (s.Length < 8) return false;

            try
            {
                string padded = s.Replace('-', '+').Replace('_', '/');
                int mod = padded.Length % 4;
                if (mod == 2) padded += "==";
                else if (mod == 3) padded += "=";
                else if (mod == 1) return false;

                byte[] raw = Convert.FromBase64String(padded);
                using (MemoryStream ms = new MemoryStream(raw))
                using (BinaryReader br = new BinaryReader(ms, Encoding.UTF8))
                {
                    byte ver = br.ReadByte();
                    if (ver != 1) return false;
                    byte flags = br.ReadByte();
                    int localPort = br.ReadUInt16();
                    int extPort = br.ReadUInt16();

                    P2PEndpointBundle b = new P2PEndpointBundle();
                    b.UpnpMapped = (flags & 1) != 0;
                    if ((flags & 4) != 0) b.NatType = NatMappingType.SymmetricStrict;
                    else if ((flags & 2) != 0) b.NatType = NatMappingType.ConePunchable;
                    else if (b.UpnpMapped) b.NatType = NatMappingType.DirectOrUpnp;
                    b.RouterWanIsCgnat = (flags & 8) != 0;
                    b.LocalPort = localPort;
                    b.ExternalPort = extPort;

                    b.ExternalIPv4 = ReadIPv4(br);
                    b.LocalIPv4 = ReadIPv4(br);
                    b.VpnIPv4 = ReadIPv4(br);
                    b.GlobalIPv6 = ReadIPv6(br);
                    bundle = b;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public List<IPEndPoint> BuildCandidateEndPoints()
        {
            List<IPEndPoint> list = new List<IPEndPoint>(4);
            int lp = LocalPort > 0 && LocalPort <= 65535 ? LocalPort : 27015;
            int ep = ExternalPort > 0 && ExternalPort <= 65535 ? ExternalPort : lp;

            // Priority 1: Virtual LAN / Mesh VPN (Radmin VPN, Tailscale, ZeroTier) - works through 100% of CGNAT
            TryAddEndPoint(list, VpnIPv4, lp);
            // Priority 2: Global IPv6 (completely bypasses IPv4 CGNAT)
            TryAddEndPoint(list, GlobalIPv6, lp);
            // Priority 3: Local LAN IPv4
            TryAddEndPoint(list, LocalIPv4, lp);
            // Priority 4: External IPv4 from STUN / UPnP (for direct or UDP hole punching)
            TryAddEndPoint(list, ExternalIPv4, ep);
            return list;
        }

        private static void TryAddEndPoint(List<IPEndPoint> list, string ipStr, int port)
        {
            if (string.IsNullOrEmpty(ipStr) || port <= 0 || port > 65535) return;
            IPAddress addr;
            if (!IPAddress.TryParse(ipStr, out addr)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Address.Equals(addr) && list[i].Port == port) return;
            }
            list.Add(new IPEndPoint(addr, port));
        }

        private static void WriteIPv4(BinaryWriter bw, string ipStr)
        {
            IPAddress addr;
            if (!string.IsNullOrEmpty(ipStr) && IPAddress.TryParse(ipStr, out addr) && addr.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = addr.GetAddressBytes();
                bw.Write((byte)4);
                bw.Write(b, 0, 4);
            }
            else
            {
                bw.Write((byte)0);
            }
        }

        private static void WriteIPv6(BinaryWriter bw, string ipStr)
        {
            IPAddress addr;
            if (!string.IsNullOrEmpty(ipStr) && IPAddress.TryParse(ipStr, out addr) && addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] b = addr.GetAddressBytes();
                bw.Write((byte)16);
                bw.Write(b, 0, 16);
            }
            else
            {
                bw.Write((byte)0);
            }
        }

        private static string ReadIPv4(BinaryReader br)
        {
            byte len = br.ReadByte();
            if (len != 4) return "";
            byte[] b = br.ReadBytes(4);
            return b.Length == 4 ? new IPAddress(b).ToString() : "";
        }

        private static string ReadIPv6(BinaryReader br)
        {
            byte len = br.ReadByte();
            if (len != 16) return "";
            byte[] b = br.ReadBytes(16);
            return b.Length == 16 ? new IPAddress(b).ToString() : "";
        }
    }

    /// <summary>
    /// Pure C# 5.0 zero-dependency NAT traversal toolkit:
    /// - RFC 5389 STUN external endpoint discovery + Cone vs Symmetric NAT detection
    /// - UPnP IGD automatic UDP port mapping + CGNAT WAN detection
    /// - Global IPv6 discovery (bypasses IPv4 CGNAT)
    /// - Virtual LAN / Mesh VPN auto-detection (Radmin VPN, Tailscale, ZeroTier, Hamachi)
    /// </summary>
    public static class NatTraversalHelper
    {
        private static readonly string[] StunHosts = new string[]
        {
            "stun.l.google.com",
            "stun.cloudflare.com",
            "stun1.l.google.com"
        };
        private static readonly int[] StunPorts = new int[] { 19302, 3478, 19302 };

        private sealed class UpnpGateway
        {
            public string ControlUrl;
            public string ServiceType;
            public int MappedPort;
        }

        private static readonly object _upnpLock = new object();
        private static UpnpGateway _activeUpnpGateway;

        /// <summary>
        /// Probes local adapters (LAN, VPN, IPv6), optionally attempts UPnP UDP mapping,
        /// and performs a dual-server RFC 5389 STUN query on the requested local UDP port
        /// to detect external IP:Port and whether NAT is Cone (punchable) or Symmetric.
        /// Call BEFORE starting LiteNetLib on the same local port (with ReuseAddress = true).
        /// </summary>
        public static P2PEndpointBundle ProbeEndpointsSync(int localPort, bool tryUpnp)
        {
            P2PEndpointBundle result = new P2PEndpointBundle();
            result.LocalPort = localPort;

            DetectLocalAdapters(result);

            // 1. Optional UPnP IGD port mapping (non-fatal if router lacks UPnP or ISP uses CGNAT)
            string upnpExternalIp = "";
            if (tryUpnp && localPort > 0 && localPort <= 65535 && !string.IsNullOrEmpty(result.LocalIPv4))
            {
                bool mapped;
                string wanIp;
                if (TryMapUpnpUdp(localPort, result.LocalIPv4, out mapped, out wanIp))
                {
                    result.UpnpMapped = mapped;
                    upnpExternalIp = wanIp ?? "";
                    if (!string.IsNullOrEmpty(upnpExternalIp) && IsPrivateOrCgnatIPv4(upnpExternalIp))
                    {
                        result.RouterWanIsCgnat = true;
                        result.UpnpMapped = false;
                    }
                }
            }

            // 2. Dual-server STUN Binding Request from the exact localPort to discover WAN IP:Port & NAT type
            IPEndPoint ep1 = null;
            IPEndPoint ep2 = null;
            int actualBoundPort = localPort;

            Socket stunSock = null;
            try
            {
                stunSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                stunSock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                stunSock.ReceiveTimeout = 1300;
                stunSock.SendTimeout = 1300;
                stunSock.Bind(new IPEndPoint(IPAddress.Any, localPort));
                actualBoundPort = ((IPEndPoint)stunSock.LocalEndPoint).Port;
                result.LocalPort = actualBoundPort;

                ep1 = QueryStunServer(stunSock, StunHosts[0], StunPorts[0]);
                ep2 = QueryStunServer(stunSock, StunHosts[1], StunPorts[1]);
                if (ep2 == null)
                {
                    ep2 = QueryStunServer(stunSock, StunHosts[2], StunPorts[2]);
                }
            }
            catch
            {
            }
            finally
            {
                if (stunSock != null)
                {
                    try { stunSock.Close(); } catch { }
                }
            }

            IPEndPoint primaryStun = ep1 ?? ep2;
            if (primaryStun != null)
            {
                result.ExternalIPv4 = primaryStun.Address.ToString();
                result.ExternalPort = primaryStun.Port;
                if (ep1 != null && ep2 != null)
                {
                    if (ep1.Port == ep2.Port)
                    {
                        result.NatType = result.UpnpMapped ? NatMappingType.DirectOrUpnp : NatMappingType.ConePunchable;
                    }
                    else
                    {
                        result.NatType = NatMappingType.SymmetricStrict;
                    }
                }
                else
                {
                    result.NatType = result.UpnpMapped ? NatMappingType.DirectOrUpnp : NatMappingType.ConePunchable;
                }
            }
            else if (result.UpnpMapped && !string.IsNullOrEmpty(upnpExternalIp))
            {
                result.ExternalIPv4 = upnpExternalIp;
                result.ExternalPort = actualBoundPort;
                result.NatType = NatMappingType.DirectOrUpnp;
            }

            result.Diagnosis = BuildDiagnosis(result);
            return result;
        }

        public static void DetectLocalAdapters(P2PEndpointBundle target)
        {
            if (target == null) return;
            try
            {
                // Best-effort primary LAN IPv4 via routing table (no packets sent on UDP connect)
                try
                {
                    using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                    {
                        s.Connect("8.8.8.8", 53);
                        IPEndPoint lep = s.LocalEndPoint as IPEndPoint;
                        if (lep != null) target.LocalIPv4 = lep.Address.ToString();
                    }
                }
                catch { }

                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic == null || nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    string nameLower = ((nic.Name ?? "") + " " + (nic.Description ?? "")).ToLowerInvariant();
                    bool isRadmin = nameLower.Contains("radmin");
                    bool isTailscale = nameLower.Contains("tailscale");
                    bool isZeroTier = nameLower.Contains("zerotier");
                    bool isHamachi = nameLower.Contains("hamachi");
                    bool isVirtualOther = nameLower.Contains("virtualbox") || nameLower.Contains("vmware") || nameLower.Contains("vethernet") || nameLower.Contains("hyper-v");

                    IPInterfaceProperties props = nic.GetIPProperties();
                    if (props == null) continue;

                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                    {
                        IPAddress addr = uni.Address;
                        if (addr == null || IPAddress.IsLoopback(addr)) continue;

                        if (addr.AddressFamily == AddressFamily.InterNetwork)
                        {
                            byte[] b = addr.GetAddressBytes();
                            if (b[0] == 169 && b[1] == 254) continue; // APIPA

                            string ipStr = addr.ToString();
                            if (string.IsNullOrEmpty(target.VpnIPv4))
                            {
                                if (isRadmin || b[0] == 26)
                                {
                                    target.VpnIPv4 = ipStr;
                                    target.VpnName = "Radmin VPN";
                                }
                                else if (isTailscale || (b[0] == 100 && b[1] >= 64 && b[1] <= 127))
                                {
                                    target.VpnIPv4 = ipStr;
                                    target.VpnName = "Tailscale";
                                }
                                else if (isZeroTier)
                                {
                                    target.VpnIPv4 = ipStr;
                                    target.VpnName = "ZeroTier";
                                }
                                else if (isHamachi || b[0] == 25)
                                {
                                    target.VpnIPv4 = ipStr;
                                    target.VpnName = "Hamachi";
                                }
                            }

                            if (string.IsNullOrEmpty(target.LocalIPv4) && !isVirtualOther && !isRadmin && !isTailscale && !isZeroTier && !isHamachi)
                            {
                                target.LocalIPv4 = ipStr;
                            }
                        }
                        else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            if (string.IsNullOrEmpty(target.GlobalIPv6) && !isVirtualOther && IsGlobalUnicastIPv6(addr))
                            {
                                target.GlobalIPv6 = addr.ToString();
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IsGlobalUnicastIPv6(IPAddress addr)
        {
            if (addr.AddressFamily != AddressFamily.InterNetworkV6) return false;
            if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Multicast || addr.IsIPv6Teredo)
            {
                return false;
            }
            byte[] b = addr.GetAddressBytes();
            // Global unicast IPv6 is 2000::/3 (first byte 0x20..0x3F); skip ULA fc00::/7
            return (b[0] & 0xE0) == 0x20;
        }

        public static bool IsPrivateOrCgnatIPv4(string ipStr)
        {
            IPAddress addr;
            if (!IPAddress.TryParse(ipStr, out addr) || addr.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = addr.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // RFC 6598 CGNAT!
            return false;
        }

        private static string BuildDiagnosis(P2PEndpointBundle b)
        {
            List<string> parts = new List<string>(4);
            if (!string.IsNullOrEmpty(b.VpnIPv4))
            {
                parts.Add(b.VpnName + " (" + b.VpnIPv4 + ")");
            }
            if (!string.IsNullOrEmpty(b.GlobalIPv6))
            {
                parts.Add("IPv6 directo");
            }
            if (b.UpnpMapped)
            {
                parts.Add("UPnP abierto");
            }
            else if (b.RouterWanIsCgnat)
            {
                parts.Add("CGNAT detectado");
            }

            if (b.NatType == NatMappingType.ConePunchable)
            {
                parts.Add("NAT Cono (P2P Punch OK)");
            }
            else if (b.NatType == NatMappingType.SymmetricStrict)
            {
                parts.Add("CGNAT Simetrico (usa Steam/IPv6/VPN)");
            }

            return parts.Count > 0 ? string.Join(" | ", parts.ToArray()) : "Solo red local (sin STUN)";
        }

        // --- RFC 5389 STUN Client ---

        private static IPEndPoint QueryStunServer(Socket sock, string host, int port)
        {
            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                IPAddress ipv4 = null;
                for (int i = 0; i < addrs.Length; i++)
                {
                    if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                    {
                        ipv4 = addrs[i];
                        break;
                    }
                }
                if (ipv4 == null) return null;

                byte[] txId = new byte[12];
                new Random(Environment.TickCount ^ host.GetHashCode()).NextBytes(txId);

                byte[] req = new byte[20];
                req[0] = 0x00; req[1] = 0x01; // Binding Request
                req[2] = 0x00; req[3] = 0x00; // Length = 0
                req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42; // Magic Cookie 0x2112A442
                Buffer.BlockCopy(txId, 0, req, 8, 12);

                IPEndPoint remote = new IPEndPoint(ipv4, port);
                sock.SendTo(req, remote);

                byte[] resp = new byte[512];
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n = sock.ReceiveFrom(resp, ref from);
                if (n < 20) return null;
                if (resp[0] != 0x01 || resp[1] != 0x01) return null; // Binding Success Response
                for (int i = 0; i < 12; i++)
                {
                    if (resp[8 + i] != txId[i]) return null;
                }

                int pos = 20;
                while (pos + 4 <= n)
                {
                    int attrType = (resp[pos] << 8) | resp[pos + 1];
                    int attrLen = (resp[pos + 2] << 8) | resp[pos + 3];
                    pos += 4;
                    if (pos + attrLen > n) break;

                    if (attrType == 0x0020 && attrLen >= 8 && resp[pos + 1] == 0x01) // XOR-MAPPED-ADDRESS IPv4
                    {
                        int xPort = ((resp[pos + 2] << 8) | resp[pos + 3]) ^ 0x2112;
                        byte[] ipBytes = new byte[4];
                        ipBytes[0] = (byte)(resp[pos + 4] ^ 0x21);
                        ipBytes[1] = (byte)(resp[pos + 5] ^ 0x12);
                        ipBytes[2] = (byte)(resp[pos + 6] ^ 0xA4);
                        ipBytes[3] = (byte)(resp[pos + 7] ^ 0x42);
                        return new IPEndPoint(new IPAddress(ipBytes), xPort);
                    }
                    else if (attrType == 0x0001 && attrLen >= 8 && resp[pos + 1] == 0x01) // MAPPED-ADDRESS IPv4
                    {
                        int mPort = (resp[pos + 2] << 8) | resp[pos + 3];
                        byte[] ipBytes = new byte[4];
                        Buffer.BlockCopy(resp, pos + 4, ipBytes, 0, 4);
                        return new IPEndPoint(new IPAddress(ipBytes), mPort);
                    }

                    int pad = (4 - (attrLen % 4)) % 4;
                    pos += attrLen + pad;
                }
            }
            catch
            {
            }
            return null;
        }

        // --- Pure C# 5.0 UPnP IGD (SSDP + SOAP AddPortMapping) ---

        private static bool TryMapUpnpUdp(int port, string localIp, out bool mapped, out string externalIp)
        {
            mapped = false;
            externalIp = "";

            try
            {
                string location = DiscoverUpnpLocation();
                if (string.IsNullOrEmpty(location)) return false;

                string controlUrl;
                string serviceType;
                if (!FetchUpnpControlUrl(location, out controlUrl, out serviceType)) return false;

                externalIp = InvokeUpnpGetExternalIp(controlUrl, serviceType);

                string soapBody =
                    "<?xml version=\"1.0\"?>" +
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    "<s:Body><u:AddPortMapping xmlns:u=\"" + serviceType + "\">" +
                    "<NewRemoteHost></NewRemoteHost>" +
                    "<NewExternalPort>" + port + "</NewExternalPort>" +
                    "<NewProtocol>UDP</NewProtocol>" +
                    "<NewInternalPort>" + port + "</NewInternalPort>" +
                    "<NewInternalClient>" + localIp + "</NewInternalClient>" +
                    "<NewEnabled>1</NewEnabled>" +
                    "<NewPortMappingDescription>SlimeRancherMP</NewPortMappingDescription>" +
                    "<NewLeaseDuration>3600</NewLeaseDuration>" +
                    "</u:AddPortMapping></s:Body></s:Envelope>";

                string resp = PostSoap(controlUrl, serviceType + "#AddPortMapping", soapBody);
                if (resp != null)
                {
                    mapped = true;
                    lock (_upnpLock)
                    {
                        _activeUpnpGateway = new UpnpGateway
                        {
                            ControlUrl = controlUrl,
                            ServiceType = serviceType,
                            MappedPort = port
                        };
                    }
                    return true;
                }
                return !string.IsNullOrEmpty(externalIp);
            }
            catch
            {
                return false;
            }
        }

        public static void CleanupUpnpMappingAsync()
        {
            UpnpGateway gw;
            lock (_upnpLock)
            {
                gw = _activeUpnpGateway;
                _activeUpnpGateway = null;
            }
            if (gw == null) return;

            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                try
                {
                    string soapBody =
                        "<?xml version=\"1.0\"?>" +
                        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                        "<s:Body><u:DeletePortMapping xmlns:u=\"" + gw.ServiceType + "\">" +
                        "<NewRemoteHost></NewRemoteHost>" +
                        "<NewExternalPort>" + gw.MappedPort + "</NewExternalPort>" +
                        "<NewProtocol>UDP</NewProtocol>" +
                        "</u:DeletePortMapping></s:Body></s:Envelope>";
                    PostSoap(gw.ControlUrl, gw.ServiceType + "#DeletePortMapping", soapBody);
                }
                catch { }
            });
        }

        private static string DiscoverUpnpLocation()
        {
            string[] targets = new string[]
            {
                "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
                "urn:schemas-upnp-org:service:WANIPConnection:1",
                "urn:schemas-upnp-org:service:WANPPPConnection:1"
            };

            Socket sock = null;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.ReceiveTimeout = 900;
                sock.Bind(new IPEndPoint(IPAddress.Any, 0));
                IPEndPoint multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);

                for (int i = 0; i < targets.Length; i++)
                {
                    string req =
                        "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "ST: " + targets[i] + "\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 1\r\n\r\n";
                    byte[] data = Encoding.ASCII.GetBytes(req);
                    sock.SendTo(data, multicast);
                }

                byte[] buf = new byte[4096];
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                for (int tries = 0; tries < 4; tries++)
                {
                    int n = sock.ReceiveFrom(buf, ref from);
                    if (n <= 0) break;
                    string text = Encoding.ASCII.GetString(buf, 0, n);
                    Match m = Regex.Match(text, @"LOCATION:\s*(\S+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        return m.Groups[1].Value.Trim();
                    }
                }
            }
            catch { }
            finally
            {
                if (sock != null)
                {
                    try { sock.Close(); } catch { }
                }
            }
            return null;
        }

        private static bool FetchUpnpControlUrl(string location, out string controlUrl, out string serviceType)
        {
            controlUrl = null;
            serviceType = null;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(location);
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                string xml;
                using (WebResponse resp = req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                {
                    xml = sr.ReadToEnd();
                }

                MatchCollection services = Regex.Matches(xml, @"<service>([\s\S]*?)</service>", RegexOptions.IgnoreCase);
                for (int i = 0; i < services.Count; i++)
                {
                    string block = services[i].Groups[1].Value;
                    Match st = Regex.Match(block, @"<serviceType>\s*([^<]+?)\s*</serviceType>", RegexOptions.IgnoreCase);
                    Match cu = Regex.Match(block, @"<controlURL>\s*([^<]+?)\s*</controlURL>", RegexOptions.IgnoreCase);
                    if (st.Success && cu.Success)
                    {
                        string stVal = st.Groups[1].Value.Trim();
                        if (stVal.IndexOf("WANIPConnection", StringComparison.OrdinalIgnoreCase) >= 0
                            || stVal.IndexOf("WANPPPConnection", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Uri baseUri = new Uri(location);
                            Uri resolved = new Uri(baseUri, cu.Groups[1].Value.Trim());
                            controlUrl = resolved.ToString();
                            serviceType = stVal;
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static string InvokeUpnpGetExternalIp(string controlUrl, string serviceType)
        {
            string soapBody =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:GetExternalIPAddress xmlns:u=\"" + serviceType + "\"/></s:Body></s:Envelope>";
            string resp = PostSoap(controlUrl, serviceType + "#GetExternalIPAddress", soapBody);
            if (string.IsNullOrEmpty(resp)) return "";
            Match m = Regex.Match(resp, @"<NewExternalIPAddress>\s*([^<]+?)\s*</NewExternalIPAddress>", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        private static string PostSoap(string url, string soapAction, string xmlBody)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(xmlBody);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                req.ContentType = "text/xml; charset=\"utf-8\"";
                req.Headers.Add("SOAPACTION", "\"" + soapAction + "\"");
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(data, 0, data.Length);
                }
                using (WebResponse resp = req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                {
                    return sr.ReadToEnd();
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
