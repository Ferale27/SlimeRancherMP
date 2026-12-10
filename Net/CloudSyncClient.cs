using System;
using System.IO;
using System.Net;
using System.Threading;
using SlimeRancherMP.Core;

namespace SlimeRancherMP.Net
{
    /// <summary>
    /// Optional HTTP cloud synchronization client for .sav + .srmp world bundles.
    /// Supports GET /latest/{WorldUUID} and POST /upload/{WorldUUID} with WorldToken
    /// authentication and optimistic concurrency (BaseCloudVersion -> 409 Conflict).
    /// All network I/O executes on ThreadPool threads; results are polled from main thread.
    /// </summary>
    public static class CloudSyncClient
    {
        private const int BundleMagic = 0x53524D43; // "SRMC"

        public sealed class CloudResult
        {
            public bool IsUpload;
            public bool Success;
            public bool Conflict;
            public int RemoteVersion;
            public string Message;
            public byte[] SavGzBytes;
            public byte[] SrmpGzBytes;
        }

        private static readonly object _lock = new object();
        private static CloudResult _pendingResult;
        private static bool _inFlight;
        private static string _lastStatus = "Nube inactiva";

        public static bool IsBusy
        {
            get { lock (_lock) { return _inFlight; } }
        }

        public static string LastStatus
        {
            get { lock (_lock) { return _lastStatus; } }
        }

        public static CloudResult DequeueResult()
        {
            lock (_lock)
            {
                CloudResult r = _pendingResult;
                _pendingResult = null;
                return r;
            }
        }

        private static void SetStatus(string status)
        {
            lock (_lock) { _lastStatus = status; }
        }

        private static void Complete(CloudResult res)
        {
            lock (_lock)
            {
                _inFlight = false;
                _lastStatus = res.Message;
                _pendingResult = res;
            }
        }

        private static string NormalizeBaseUrl(string rawUrl)
        {
            if (string.IsNullOrEmpty(rawUrl)) return string.Empty;
            string s = rawUrl.Trim().TrimEnd('/');
            if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                s = "http://" + s;
            }
            return s;
        }

        public static bool UploadWorldAsync(string baseUrl, WorldMetadata meta, byte[] savGz, byte[] srmpGz)
        {
            string url = NormalizeBaseUrl(baseUrl);
            if (string.IsNullOrEmpty(url) || meta == null || string.IsNullOrEmpty(meta.WorldUUID) || savGz == null)
            {
                return false;
            }

            lock (_lock)
            {
                if (_inFlight) return false;
                _inFlight = true;
                _lastStatus = "Subiendo mundo v" + meta.SaveVersion + " a la nube...";
            }

            string worldUuid = meta.WorldUUID;
            string worldToken = meta.WorldToken ?? string.Empty;
            int baseVer = meta.BaseCloudVersion;
            int newVer = meta.SaveVersion;

            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                try
                {
                    byte[] body = PackBundle(newVer, savGz, srmpGz);
                    string endpoint = url + "/upload/" + Uri.EscapeDataString(worldUuid);
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(endpoint);
                    req.Method = "POST";
                    req.Timeout = 15000;
                    req.ReadWriteTimeout = 15000;
                    req.ContentType = "application/octet-stream";
                    req.Headers["X-SRMP-World-Token"] = worldToken;
                    req.Headers["X-SRMP-Base-Version"] = baseVer.ToString();
                    req.Headers["X-SRMP-New-Version"] = newVer.ToString();
                    req.ContentLength = body.Length;

                    using (Stream reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(body, 0, body.Length);
                    }

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        int confirmedVer = newVer;
                        string verHdr = resp.Headers["X-SRMP-Save-Version"];
                        int parsed;
                        if (!string.IsNullOrEmpty(verHdr) && int.TryParse(verHdr, out parsed))
                        {
                            confirmedVer = parsed;
                        }
                        Complete(new CloudResult
                        {
                            IsUpload = true,
                            Success = true,
                            RemoteVersion = confirmedVer,
                            Message = "Nube sincronizada (v" + confirmedVer + ")"
                        });
                    }
                }
                catch (WebException wex)
                {
                    using (HttpWebResponse errResp = wex.Response as HttpWebResponse)
                    {
                        if (errResp != null && (int)errResp.StatusCode == 409)
                        {
                            int remoteVer = 0;
                            string verHdr = errResp.Headers["X-SRMP-Save-Version"];
                            if (!string.IsNullOrEmpty(verHdr)) int.TryParse(verHdr, out remoteVer);
                            Complete(new CloudResult
                            {
                                IsUpload = true,
                                Success = false,
                                Conflict = true,
                                RemoteVersion = remoteVer,
                                Message = "Conflicto nube: remoto v" + remoteVer + " > base v" + baseVer
                            });
                        }
                        else
                        {
                            Complete(new CloudResult
                            {
                                IsUpload = true,
                                Success = false,
                                Message = "Error subida nube: " + wex.Message
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Complete(new CloudResult
                    {
                        IsUpload = true,
                        Success = false,
                        Message = "Error subida nube: " + ex.Message
                    });
                }
            });
            return true;
        }

        public static bool DownloadLatestAsync(string baseUrl, WorldMetadata meta)
        {
            string url = NormalizeBaseUrl(baseUrl);
            if (string.IsNullOrEmpty(url) || meta == null || string.IsNullOrEmpty(meta.WorldUUID))
            {
                return false;
            }

            lock (_lock)
            {
                if (_inFlight) return false;
                _inFlight = true;
                _lastStatus = "Consultando ultima version en nube...";
            }

            string worldUuid = meta.WorldUUID;
            string worldToken = meta.WorldToken ?? string.Empty;

            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                try
                {
                    string endpoint = url + "/latest/" + Uri.EscapeDataString(worldUuid);
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(endpoint);
                    req.Method = "GET";
                    req.Timeout = 15000;
                    req.ReadWriteTimeout = 15000;
                    req.Headers["X-SRMP-World-Token"] = worldToken;

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream s = resp.GetResponseStream())
                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while (s != null && (n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            ms.Write(buf, 0, n);
                            if (ms.Length > 24 * 1024 * 1024)
                            {
                                Complete(new CloudResult
                                {
                                    IsUpload = false,
                                    Success = false,
                                    Message = "Paquete de nube excede 24 MB."
                                });
                                return;
                            }
                        }

                        int ver;
                        byte[] savGz;
                        byte[] srmpGz;
                        if (!UnpackBundle(ms.ToArray(), out ver, out savGz, out srmpGz))
                        {
                            Complete(new CloudResult
                            {
                                IsUpload = false,
                                Success = false,
                                Message = "Paquete de nube invalido."
                            });
                            return;
                        }

                        Complete(new CloudResult
                        {
                            IsUpload = false,
                            Success = true,
                            RemoteVersion = ver,
                            SavGzBytes = savGz,
                            SrmpGzBytes = srmpGz,
                            Message = "Nube descargada (v" + ver + ")"
                        });
                    }
                }
                catch (WebException wex)
                {
                    using (HttpWebResponse errResp = wex.Response as HttpWebResponse)
                    {
                        if (errResp != null && errResp.StatusCode == HttpStatusCode.NotFound)
                        {
                            Complete(new CloudResult
                            {
                                IsUpload = false,
                                Success = false,
                                Message = "Sin copia en nube todavia."
                            });
                        }
                        else
                        {
                            Complete(new CloudResult
                            {
                                IsUpload = false,
                                Success = false,
                                Message = "Error descarga nube: " + wex.Message
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Complete(new CloudResult
                    {
                        IsUpload = false,
                        Success = false,
                        Message = "Error descarga nube: " + ex.Message
                    });
                }
            });
            return true;
        }

        public static byte[] PackBundle(int saveVersion, byte[] savGz, byte[] srmpGz)
        {
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(BundleMagic);
                pw.WriteInt32(saveVersion);
                pw.WriteBytes(savGz ?? new byte[0]);
                pw.WriteBytes(srmpGz ?? new byte[0]);
                return pw.ToArray();
            }
        }

        public static bool UnpackBundle(byte[] data, out int saveVersion, out byte[] savGz, out byte[] srmpGz)
        {
            saveVersion = 0;
            savGz = null;
            srmpGz = null;
            if (data == null || data.Length < 12) return false;
            try
            {
                using (PacketReader pr = new PacketReader(data))
                {
                    int magic = pr.ReadInt32();
                    if (magic != BundleMagic) return false;
                    saveVersion = pr.ReadInt32();
                    savGz = pr.ReadBytes();
                    srmpGz = pr.ReadBytes();
                    return savGz != null && savGz.Length > 0;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
