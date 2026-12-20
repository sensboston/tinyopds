/*
 * This file is part of TinyOPDS server project
 * https://github.com/sensboston/tinyopds
 *
 * Copyright (c) 2013-2025 SeNSSoFT
 * SPDX-License-Identifier: MIT
 *
 * This module contains improved HTTP processor implementation
 * and abstract class for HTTP server with enhanced stability
 * and request cancellation support
 * 
 */

using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.ComponentModel;
using System.Security.Cryptography;

namespace TinyOPDS.Server
{
    /// <summary>
    /// Basic credentials (unencrypted)
    /// </summary>
    public class Credential
    {
        public string User { get; set; }
        public string Password { get; set; }
        public Credential(string user, string password) { User = user; Password = password; }
    }

    /// <summary>
    /// Session info for better authorization persistence
    /// </summary>
    public class SessionInfo
    {
        public string Token { get; set; }
        public string IpAddress { get; set; }
        public DateTime Created { get; set; }
        public DateTime LastAccess { get; set; }
        public string Username { get; set; }
        public string UserAgent { get; set; }

        // Permanent sessions - never expire
        private const int SessionTimeoutDays = 365 * 10; // 10 years

        public bool IsValid()
        {
            return (DateTime.UtcNow - LastAccess).TotalDays < SessionTimeoutDays;
        }

        public void UpdateLastAccess()
        {
            LastAccess = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Temporary authorization cache entry
    /// </summary>
    public class AuthCacheEntry
    {
        public string ClientFingerprint { get; set; }
        public DateTime AuthorizedAt { get; set; }
        public DateTime LastAccess { get; set; }
        public string Username { get; set; }

        // Permanent cache - never expire  
        private const int CacheTimeoutMinutes = 60 * 24 * 365; // 1 year in minutes

        public bool IsValid()
        {
            return (DateTime.UtcNow - LastAccess).TotalMinutes < CacheTimeoutMinutes;
        }

        public void UpdateLastAccess()
        {
            LastAccess = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Wrong logins of a client
    /// </summary>
    public class BanEntry
    {
        public int Failures { get; set; }
        public DateTime LastFailure { get; set; }

        public bool IsBanned
        {
            get
            {
                return Failures >= Properties.Settings.Default.WrongAttemptsCount &&
                       DateTime.UtcNow - LastFailure < HttpProcessor.BanDuration;
            }
        }
    }

    /// <summary>
    /// Simple HTTP processor with client tracking
    /// </summary>
    public class HttpProcessor : IDisposable
    {
        public TcpClient Socket;
        public HttpServer Server;

        private Stream inputStream;
        public StreamWriter OutputStream;

        public string HttpMethod;
        public string HttpUrl;
        public string HttpProtocolVersion;
        public Dictionary<string, string> HttpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string ClientHash { get; private set; }
        public string ClientFingerprint { get; private set; }
        public string RealClientIP { get; private set; }
        public string Username { get; private set; }

        public static BindingList<Credential> Credentials = new BindingList<Credential>();

        public static Dictionary<string, SessionInfo> AuthorizedSessions = new Dictionary<string, SessionInfo>();
        private static readonly object sessionLock = new object();

        private static Dictionary<string, AuthCacheEntry> AuthorizationCache = new Dictionary<string, AuthCacheEntry>();
        private static readonly object authCacheLock = new object();
        private static DateTime lastCacheCleanup = DateTime.UtcNow;

        // Clients that sent wrong credentials, by network key (ClientNetworkKey). A client is banned for
        // BanDuration after WrongAttemptsCount wrong logins in a row; bans are kept in settings over restarts
        public static Dictionary<string, BanEntry> BannedClients = new Dictionary<string, BanEntry>();
        internal static readonly object bannedLock = new object();
        private static bool bannedClientsLoaded = false;
        internal static readonly TimeSpan BanDuration = TimeSpan.FromHours(24);

        private static readonly Dictionary<string, string> credentialCache = new Dictionary<string, string>();
        private static readonly object credentialCacheLock = new object();
        private static DateTime lastCredentialCacheUpdate = DateTime.MinValue;

        // Permanent authorized clients storage
        private static HashSet<string> PermanentlyAuthorizedFingerprints = new HashSet<string>();
        private static readonly object permanentAuthLock = new object();
        private static bool permanentAuthLoaded = false;

        // IP addresses clients have logged in from: reader apps (FBReader) load covers without credentials
        // and with another user agent, so images are given to these addresses
        private static readonly HashSet<string> AuthorizedIPs = new HashSet<string>();
        private static readonly object authorizedIPsLock = new object();

        // Shared SHA256 instance for better performance
        private static readonly SHA256 sha256Instance = SHA256.Create();
        private static readonly object sha256Lock = new object();

        private const int MAX_POST_SIZE = 1024 * 64;
        private const int OUTPUT_BUFFER_SIZE = 1024 * 128;

        private bool disposed = false;

        public static void ClearAllAuthorizedClients()
        {
            lock (authCacheLock)
            {
                AuthorizationCache.Clear();
            }

            lock (sessionLock)
            {
                AuthorizedSessions.Clear();
            }

            lock (bannedLock)
            {
                BannedClients.Clear();
                bannedClientsLoaded = true;
            }
            Properties.Settings.Default.BannedClients = string.Empty;

            lock (authorizedIPsLock)
            {
                AuthorizedIPs.Clear();
            }

            lock (permanentAuthLock)
            {
                PermanentlyAuthorizedFingerprints.Clear();
                permanentAuthLoaded = false; // Reset the flag
            }

            lock (credentialCacheLock)
            {
                lastCredentialCacheUpdate = DateTime.MinValue; // Force cache refresh
            }

            Properties.Settings.Default.AuthorizedClients = string.Empty;
            Properties.Settings.Default.CredentialsHash = CredentialsHash();
            Properties.Settings.Default.Save();

            Log.WriteLine(LogLevel.Info, "All authorized clients, sessions, and banned clients cleared");
        }

        /// <summary>
        /// Clients are remembered over restarts; they are forgotten only when credentials were changed
        /// since they logged in (credentials may be changed in config or environment while the server is down)
        /// </summary>
        public static void ForgetClientsIfCredentialsChanged()
        {
            string hash = CredentialsHash();
            string saved = Properties.Settings.Default.CredentialsHash ?? string.Empty;
            if (hash == saved) return;

            if (string.IsNullOrEmpty(saved))
            {
                // First start of a version that keeps the hash: clients authorized before are kept
                Properties.Settings.Default.CredentialsHash = hash;
                Properties.Settings.Default.Save();
            }
            else
            {
                Log.WriteLine(LogLevel.Authentication, "Credentials were changed, authorized clients are forgotten");
                ClearAllAuthorizedClients();
            }
        }

        private static string CredentialsHash()
        {
            var text = new System.Text.StringBuilder();
            foreach (Credential cred in Credentials.OrderBy(c => c.User, StringComparer.Ordinal))
                text.Append(cred.User).Append(':').Append(cred.Password).Append('\n');

            lock (sha256Lock)
            {
                return Convert.ToBase64String(sha256Instance.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
            }
        }

        public HttpProcessor(TcpClient socket, HttpServer server)
        {
            Socket = socket;
            Server = server;
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposed)
            {
                if (disposing)
                {
                    OutputStream?.Dispose();
                    inputStream?.Dispose();
                }
                disposed = true;
            }
        }

        private string StreamReadLine(Stream inputStream)
        {
            if (inputStream == null || !inputStream.CanRead) return string.Empty;

            var buffer = new System.Text.StringBuilder(256);

            while (true)
            {
                int next_char;
                try
                {
                    next_char = inputStream.ReadByte();
                }
                catch
                {
                    break;
                }

                if (next_char == -1) break; // EOF
                if (next_char == '\n') break;
                if (next_char == '\r') continue;

                buffer.Append((char)next_char);

                if (buffer.Length > 8192) break;
            }

            return buffer.ToString();
        }

        private static string GenerateSessionToken()
        {
            using (var rng = new RNGCryptoServiceProvider())
            {
                var bytes = new byte[32];
                rng.GetBytes(bytes);
                return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
            }
        }

        private string GetSessionTokenFromCookie()
        {
            if (HttpHeaders.ContainsKey("Cookie"))
            {
                var cookies = HttpHeaders["Cookie"].Split(';');
                foreach (var cookie in cookies)
                {
                    var parts = cookie.Trim().Split('=');
                    if (parts.Length == 2 && parts[0] == "TinyOPDS_Session")
                    {
                        return parts[1];
                    }
                }
            }
            return null;
        }

        private static readonly string[] CloudflareRanges = new string[]
        {
            "103.21.", "103.22.", "103.31.",
            "104.16.", "104.17.", "104.18.", "104.19.",
            "104.20.", "104.21.", "104.22.", "104.23.",
            "104.24.", "104.25.", "104.26.", "104.27.",
            "108.162.",
            "131.0.72.",
            "141.101.",
            "162.158.", "162.159.",
            "172.64.", "172.65.", "172.66.", "172.67.",
            "172.68.", "172.69.", "172.70.", "172.71.",
            "173.245.",
            "188.114.",
            "190.93.",
            "197.234.",
            "198.41."
        };

        // Check if IP belongs to Cloudflare
        private bool IsCloudflareIP(string ip)
        {
            foreach (string range in CloudflareRanges)
            {
                if (ip.StartsWith(range))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Address that identifies a client: IPv4 address or IPv6 /64 network. Devices change their IPv6
        /// address inside the network prefix (privacy extensions, Android does it daily), so a client
        /// authorized by full IPv6 address became unknown the next day
        /// </summary>
        internal static string ClientNetworkKey(string ip)
        {
            if (!IPAddress.TryParse(ip, out IPAddress address)) return ip;

            if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();

            if (address.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(address))
            {
                byte[] bytes = address.GetAddressBytes();
                for (int i = 8; i < bytes.Length; i++) bytes[i] = 0;
                return new IPAddress(bytes) + "/64";
            }

            return address.ToString();
        }

        private string GenerateClientFingerprint(string clientKey, string userAgent)
        {
            // Fingerprint must always include client address: User-Agent alone is not a secret
            // and can be set to anything by any client
            string fingerprint = clientKey + "|" + (userAgent ?? "unknown");

            // Use shared SHA256 instance for better performance
            lock (sha256Lock)
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(fingerprint);
                byte[] hash = sha256Instance.ComputeHash(bytes);
                return Convert.ToBase64String(hash);
            }
        }

        // Load permanently authorized fingerprints from settings
        private static void LoadPermanentlyAuthorized()
        {
            lock (permanentAuthLock)
            {
                if (!permanentAuthLoaded)
                {
                    var saved = Properties.Settings.Default.AuthorizedClients ?? "";
                    if (!string.IsNullOrEmpty(saved))
                    {
                        var fingerprints = saved.Split(',');
                        foreach (var fp in fingerprints)
                        {
                            if (!string.IsNullOrWhiteSpace(fp))
                                PermanentlyAuthorizedFingerprints.Add(fp.Trim());
                        }
                    }
                    permanentAuthLoaded = true;
                }
            }
        }

        // Save fingerprint as permanently authorized
        private static void SavePermanentlyAuthorized(string fingerprint)
        {
            lock (permanentAuthLock)
            {
                if (!PermanentlyAuthorizedFingerprints.Contains(fingerprint))
                {
                    PermanentlyAuthorizedFingerprints.Add(fingerprint);

                    // Save to settings
                    Properties.Settings.Default.AuthorizedClients =
                        string.Join(",", PermanentlyAuthorizedFingerprints);
                    Properties.Settings.Default.Save();

                    Log.WriteLine(LogLevel.Authentication,
                        "Permanently saved authorization for fingerprint: {0}", fingerprint);
                }
            }
        }

        // Load bans from settings ("key|failures|last failure ticks", comma separated)
        private static void LoadBannedClients()
        {
            lock (bannedLock)
            {
                if (bannedClientsLoaded) return;
                bannedClientsLoaded = true;

                foreach (string item in (Properties.Settings.Default.BannedClients ?? "").Split(','))
                {
                    string[] parts = item.Split('|');
                    if (parts.Length == 3 && int.TryParse(parts[1], out int failures) && long.TryParse(parts[2], out long ticks))
                    {
                        var entry = new BanEntry { Failures = failures, LastFailure = new DateTime(ticks, DateTimeKind.Utc) };
                        if (entry.IsBanned) BannedClients[parts[0]] = entry;
                    }
                }
            }
        }

        // Save active bans to settings (must be called under bannedLock)
        private static void SaveBannedClients()
        {
            Properties.Settings.Default.BannedClients = string.Join(",", BannedClients
                .Where(b => b.Value.IsBanned)
                .Select(b => b.Key + "|" + b.Value.Failures + "|" + b.Value.LastFailure.Ticks));
            Properties.Settings.Default.Save();
        }

        // Is the client banned now; expired bans are removed
        private static bool IsBanned(string clientKey)
        {
            lock (bannedLock)
            {
                if (!BannedClients.TryGetValue(clientKey, out BanEntry entry)) return false;
                if (entry.IsBanned) return true;

                if (DateTime.UtcNow - entry.LastFailure >= BanDuration)
                {
                    bool wasBanned = entry.Failures >= Properties.Settings.Default.WrongAttemptsCount;
                    BannedClients.Remove(clientKey);
                    if (wasBanned) SaveBannedClients();
                }
                return false;
            }
        }

        // Count a wrong login; the client is banned when the count reaches the limit
        private static void RegisterWrongLogin(string clientKey)
        {
            lock (bannedLock)
            {
                if (!BannedClients.TryGetValue(clientKey, out BanEntry entry))
                    BannedClients[clientKey] = entry = new BanEntry();
                entry.Failures++;
                entry.LastFailure = DateTime.UtcNow;

                if (entry.IsBanned)
                {
                    SaveBannedClients();
                    Log.WriteLine(LogLevel.Authentication, "Client {0} is banned for {1} hours after {2} wrong logins",
                        clientKey, BanDuration.TotalHours, entry.Failures);
                }
            }
        }

        public void Process()
        {
            try
            {
                ProcessInternal();
            }
            catch (SocketException se)
            {
                Log.WriteLine(LogLevel.Error, "Socket error in Process(): {0}", se.Message);
            }
            catch (IOException ioe)
            {
                Log.WriteLine(LogLevel.Error, "IO error in Process(): {0}", ioe.Message);
            }
            catch (Exception e)
            {
                Log.WriteLine(LogLevel.Error, "Unexpected error in Process(): {0}", e.Message);
            }
            finally
            {
                CleanupConnection();
            }
        }

        private void ProcessInternal()
        {
            inputStream = new BufferedStream(Socket.GetStream());

            if (ParseRequest())
            {
                OutputStream = new StreamWriter(new BufferedStream(Socket.GetStream(), OUTPUT_BUFFER_SIZE))
                {
                    AutoFlush = true
                };

                ReadHeaders();

                bool authorized = true;
                bool checkLogin = true;

                string directIP = (Socket.Client.RemoteEndPoint as IPEndPoint).Address.ToString();
                this.RealClientIP = CalculateRealClientIP(directIP);
                string userAgent = HttpHeaders.ContainsKey("User-Agent") ? HttpHeaders["User-Agent"] : "";

                Log.WriteLine(LogLevel.Info, "Request from {0} (direct: {1}): {2}",
                    RealClientIP, directIP, HttpUrl);

                string clientKey = ClientNetworkKey(RealClientIP);
                this.ClientHash = Utils.CreateGuid(Utils.IsoOidNamespace, RealClientIP).ToString();
                this.ClientFingerprint = GenerateClientFingerprint(clientKey, userAgent);
                bool wrongCredentials = false;

                string sessionToken = null;
                bool sendSessionCookie = false;

                // Load permanently authorized clients on first use
                LoadPermanentlyAuthorized();

                // The icons of the site are not behind the login: browsers (mobile Chrome) load them without the
                // credentials of the page, and they are the icons of the program, nothing of the library
                if (Properties.Settings.Default.UseHTTPAuth && !IsSiteIcon(HttpUrl))
                {
                    authorized = false;

                    bool isImageRequest = HttpUrl.Contains("/cover/") ||
                                        HttpUrl.Contains("/thumbnail/") ||
                                        HttpUrl.EndsWith(".jpeg") ||
                                        HttpUrl.EndsWith(".jpg") ||
                                        HttpUrl.EndsWith(".png");

                    // Check if banned
                    if (Properties.Settings.Default.BanClients)
                    {
                        LoadBannedClients();
                        if (IsBanned(clientKey))
                        {
                            checkLogin = false;
                            Log.WriteLine(LogLevel.Authentication, "Banned client {0}: {1}", clientKey, HttpUrl);
                            WriteForbidden();
                            return;
                        }
                    }

                    if (checkLogin)
                    {
                        // First check if permanently authorized
                        lock (permanentAuthLock)
                        {
                            if (PermanentlyAuthorizedFingerprints.Contains(ClientFingerprint))
                            {
                                authorized = true;
                                this.Username = "permanent_user";
                                Log.WriteLine(LogLevel.Info,
                                    "Permanently authorized client from {0}", RealClientIP);
                            }
                        }

                        if (!authorized && Properties.Settings.Default.RememberClients)
                        {
                            // Check session cookie
                            sessionToken = GetSessionTokenFromCookie();

                            if (!string.IsNullOrEmpty(sessionToken))
                            {
                                lock (sessionLock)
                                {
                                    if (AuthorizedSessions.ContainsKey(sessionToken))
                                    {
                                        var session = AuthorizedSessions[sessionToken];

                                        // Simplified validation for permanent sessions
                                        if (session.IsValid())
                                        {
                                            session.UpdateLastAccess();
                                            authorized = true;
                                            this.Username = session.Username;
                                            Log.WriteLine(LogLevel.Info,
                                                "Session authenticated for user {0} from {1}",
                                                session.Username, RealClientIP);
                                        }
                                    }
                                }
                            }

                            // Check authorization cache
                            if (!authorized)
                            {
                                lock (authCacheLock)
                                {
                                    if (AuthorizationCache.ContainsKey(ClientFingerprint))
                                    {
                                        var entry = AuthorizationCache[ClientFingerprint];
                                        if (entry.IsValid())
                                        {
                                            entry.UpdateLastAccess();
                                            authorized = true;
                                            this.Username = entry.Username;
                                            Log.WriteLine(LogLevel.Info,
                                                "Cached authorization for {0} from {1}", entry.Username, RealClientIP);
                                        }
                                    }
                                }
                            }
                        }

                        // Try HTTP Basic Auth. An empty header is no credentials: requests coming through a tunnel
                        // (cloudflared) have it, and the first request of every client would count as a wrong login
                        if (!authorized && HttpHeaders.TryGetValue("Authorization", out string authHeader) &&
                            !string.IsNullOrWhiteSpace(authHeader))
                        {
                            string hash = authHeader.Trim();

                            // Wrong or malformed credentials count as a wrong login, a request without them doesn't
                            wrongCredentials = true;

                            if (!hash.StartsWith("Basic "))
                            {
                                int space = hash.IndexOf(' ');
                                Log.WriteLine(LogLevel.Authentication, "Unsupported authorization scheme '{0}' from {1}",
                                    space > 0 ? hash.Substring(0, space) : hash, RealClientIP);
                            }
                            else
                            {
                                try
                                {
                                    // Split on the first colon only: password itself may contain colons (RFC 7617)
                                    string[] credential = hash.Substring(6).DecodeFromBase64().Split(new[] { ':' }, 2);

                                    if (credential.Length == 2)
                                    {
                                        string user = credential[0];
                                        string password = credential[1];

                                        authorized = ValidateCredentials(user, password);
                                        if (authorized)
                                        {
                                            this.Username = user;
                                            wrongCredentials = false;

                                            lock (bannedLock)
                                            {
                                                BannedClients.Remove(clientKey);
                                            }

                                            // Save as permanently authorized
                                            SavePermanentlyAuthorized(ClientFingerprint);

                                            if (Properties.Settings.Default.RememberClients)
                                            {
                                                // Create session
                                                sessionToken = GenerateSessionToken();
                                                var sessionInfo = new SessionInfo
                                                {
                                                    Token = sessionToken,
                                                    IpAddress = RealClientIP,
                                                    Created = DateTime.UtcNow,
                                                    LastAccess = DateTime.UtcNow,
                                                    Username = user,
                                                    UserAgent = userAgent
                                                };

                                                lock (sessionLock)
                                                {
                                                    AuthorizedSessions[sessionToken] = sessionInfo;
                                                }

                                                sendSessionCookie = true;

                                                // Add to cache
                                                lock (authCacheLock)
                                                {
                                                    AuthorizationCache[ClientFingerprint] = new AuthCacheEntry
                                                    {
                                                        ClientFingerprint = ClientFingerprint,
                                                        AuthorizedAt = DateTime.UtcNow,
                                                        LastAccess = DateTime.UtcNow,
                                                        Username = user
                                                    };
                                                }
                                            }

                                            HttpServer.ServerStatistics.IncrementSuccessfulLoginAttempts();
                                            Log.WriteLine(LogLevel.Authentication,
                                                "User {0} from {1} successfully logged in", user, RealClientIP);
                                        }
                                        else
                                        {
                                            Log.WriteLine(LogLevel.Authentication,
                                                "Authentication failed! IP: {0} user: {1}", RealClientIP, user);
                                        }
                                    }
                                    else
                                    {
                                        Log.WriteLine(LogLevel.Authentication,
                                            "Malformed Basic credentials (no user:password) from {0}", RealClientIP);
                                    }
                                }
                                catch (Exception e)
                                {
                                    Log.WriteLine(LogLevel.Authentication,
                                        "Authentication exception: IP: {0}, {1}", RealClientIP, e.Message);
                                }
                            }
                        }

                        lock (authorizedIPsLock)
                        {
                            if (authorized)
                            {
                                AuthorizedIPs.Add(clientKey);
                            }
                            else if (isImageRequest && AuthorizedIPs.Contains(clientKey))
                            {
                                authorized = true;
                                Log.WriteLine(LogLevel.Info, "Image request from authorized client {0}", clientKey);
                            }
                        }
                    }
                }

                if (authorized)
                {
                    HttpServer.ServerStatistics.AddClient(ClientHash, Username);

                    if (HttpMethod.Equals("GET"))
                    {
                        HttpServer.ServerStatistics.IncrementGetRequests();

                        if (sendSessionCookie && !string.IsNullOrEmpty(sessionToken))
                        {
                            HandleGETRequestWithSession(sessionToken);
                        }
                        else
                        {
                            HandleGETRequest();
                        }
                    }
                    else if (HttpMethod.Equals("POST"))
                    {
                        HttpServer.ServerStatistics.IncrementPostRequests();
                        HandlePOSTRequest();
                    }
                }
                else
                {
                    Log.WriteLine(LogLevel.Authentication, "Unauthorized: IP={0}, URL={1}, UserAgent={2}, HasAuth={3}",
                        RealClientIP, HttpUrl, userAgent,
                        HttpHeaders.TryGetValue("Authorization", out string authValue) && !string.IsNullOrWhiteSpace(authValue));

                    // A request without credentials is the usual first request of a client (and of scanners):
                    // it gets the login challenge but is not a wrong login
                    if (wrongCredentials)
                    {
                        if (Properties.Settings.Default.BanClients) RegisterWrongLogin(clientKey);
                        HttpServer.ServerStatistics.IncrementWrongLoginAttempts();
                    }

                    WriteNotAuthorized();
                }
            }

            if (OutputStream != null && OutputStream.BaseStream.CanWrite)
            {
                try
                {
                    OutputStream.Flush();
                }
                catch (Exception e)
                {
                    Log.WriteLine(LogLevel.Error, "outputStream.Flush() exception: {0}", e.Message);
                }
            }
        }

        private void CleanupConnection()
        {
            try { Socket?.Close(); } catch { }
            try { inputStream?.Dispose(); OutputStream?.Dispose(); }
            catch { }
            finally
            {
                inputStream = null;
                OutputStream = null;
                Socket = null;
            }
        }

        private bool ValidateCredentials(string user, string password)
        {
            lock (credentialCacheLock)
            {
                // Update cache only if credentials changed
                bool needsUpdate = false;
                if (credentialCache.Count != Credentials.Count)
                {
                    needsUpdate = true;
                }
                else if ((DateTime.UtcNow - lastCredentialCacheUpdate).TotalMinutes > 5)
                {
                    // Periodically refresh cache
                    needsUpdate = true;
                }

                if (needsUpdate)
                {
                    credentialCache.Clear();
                    foreach (Credential cred in Credentials)
                    {
                        credentialCache[cred.User] = cred.Password;
                    }
                    lastCredentialCacheUpdate = DateTime.UtcNow;
                }

                return credentialCache.ContainsKey(user) && credentialCache[user].Equals(password);
            }
        }

        private string CalculateRealClientIP(string directIP)
        {
            bool isLocalProxy = directIP == "127.0.0.1" || directIP == "::1";

            // Cloudflare (both tunnel and proxy modes) always overwrites CF-Connecting-IP with the real
            // client address, so unlike X-Real-IP / X-Forwarded-For it can't be forged by the client
            string ip;
            if ((isLocalProxy || IsCloudflareIP(directIP)) && TryGetHeaderIP("CF-Connecting-IP", out ip))
                return ip;

            if (isLocalProxy)
            {
                Log.WriteLine(LogLevel.Info, "Tunnel request - X-Real-IP: {0}, X-Forwarded-For: {1}",
                    HttpHeaders.ContainsKey("X-Real-IP") ? HttpHeaders["X-Real-IP"] : "none",
                    HttpHeaders.ContainsKey("X-Forwarded-For") ? HttpHeaders["X-Forwarded-For"] : "none");

                // Local reverse proxy (nginx etc.)
                if (TryGetHeaderIP("X-Real-IP", out ip) || TryGetHeaderIP("X-Forwarded-For", out ip))
                    return ip;
            }

            return directIP;
        }

        /// <summary>
        /// Get client IP from proxy header; only a valid IP address is accepted
        /// (arbitrary strings must never get into client fingerprint)
        /// </summary>
        private bool TryGetHeaderIP(string headerName, out string ip)
        {
            ip = null;
            if (!HttpHeaders.TryGetValue(headerName, out string value) || string.IsNullOrEmpty(value))
                return false;

            // X-Forwarded-For may contain a chain: "client, proxy1, proxy2"
            string candidate = value.Split(',')[0].Trim();
            if (!IPAddress.TryParse(candidate, out IPAddress address))
                return false;

            ip = address.ToString();
            return true;
        }

        public bool ParseRequest()
        {
            string request = StreamReadLine(inputStream);
            if (string.IsNullOrEmpty(request)) return false;
            string[] tokens = request.Split(' ');
            if (tokens.Length != 3) return false;
            HttpMethod = tokens[0].ToUpper();
            HttpUrl = tokens[1];
            HttpProtocolVersion = tokens[2];
            return true;
        }

        public void ReadHeaders()
        {
            string line;
            while ((line = StreamReadLine(inputStream)) != null)
            {
                if (string.IsNullOrEmpty(line)) return;

                int separator = line.IndexOf(':');
                if (separator == -1)
                {
                    throw new Exception("ReadHeaders(): invalid HTTP header line: " + line);
                }
                string name = line.Substring(0, separator);
                int pos = separator + 1;
                while ((pos < line.Length) && (line[pos] == ' ')) pos++;

                string value = line.Substring(pos, line.Length - pos);
                HttpHeaders[name] = value;
            }
        }

        public void HandleGETRequest()
        {
            Server.HandleGETRequest(this);
        }

        private void HandleGETRequestWithSession(string sessionToken)
        {
            this.pendingSessionToken = sessionToken;
            Server.HandleGETRequest(this);
        }

        private string pendingSessionToken = null;

        private const int BUF_SIZE = 4096;
        public void HandlePOSTRequest()
        {
            // Uploaded books are streamed to a file, other POST requests are small
            if (HttpUrl.StartsWith("/upload", StringComparison.Ordinal))
            {
                new UploadHandler().HandleUpload(this, inputStream);
                return;
            }
            if (HttpUrl.StartsWith("/delete-book", StringComparison.Ordinal))
            {
                new UploadHandler().HandleDelete(this);
                return;
            }

            MemoryStream memStream = null;
            StreamReader reader = null;

            try
            {
                memStream = new MemoryStream();
                if (HttpHeaders.ContainsKey("Content-Length"))
                {
                    int content_len = Convert.ToInt32(HttpHeaders["Content-Length"]);
                    if (content_len > MAX_POST_SIZE)
                    {
                        throw new Exception(String.Format("POST Content-Length({0}) too big for this server", content_len));
                    }
                    byte[] buf = new byte[BUF_SIZE];
                    int to_read = content_len;
                    while (to_read > 0)
                    {
                        int numread = inputStream.Read(buf, 0, Math.Min(BUF_SIZE, to_read));
                        if (numread == 0)
                        {
                            if (to_read == 0) break;
                            else throw new Exception("Client disconnected during post");
                        }
                        to_read -= numread;
                        memStream.Write(buf, 0, numread);
                    }
                    memStream.Seek(0, SeekOrigin.Begin);
                }
                reader = new StreamReader(memStream);
                Server.HandlePOSTRequest(this, reader);
            }
            finally
            {
                reader?.Dispose();
                memStream?.Dispose();
            }
        }

        private void WriteHttpResponse(string statusLine, string additionalHeaders = null, string methodName = null, bool keepAlive = false)
        {
            try
            {
                OutputStream.Write("HTTP/1.1 " + statusLine + "\n");

                if (!string.IsNullOrEmpty(pendingSessionToken))
                {
                    bool useHttps = HttpHeaders.ContainsKey("X-Forwarded-Proto") &&
                                  HttpHeaders["X-Forwarded-Proto"].ToLower() == "https";

                    string cookieFlags = useHttps ? "Secure; " : "";

                    // Set cookie for 10 years
                    OutputStream.Write($"Set-Cookie: TinyOPDS_Session={pendingSessionToken}; " +
                                     $"HttpOnly; {cookieFlags}SameSite=Lax; Path=/; Max-Age=315360000\n");
                    pendingSessionToken = null;
                }

                if (!string.IsNullOrEmpty(additionalHeaders))
                {
                    OutputStream.Write(additionalHeaders + "\n");
                }

                if (keepAlive && HttpHeaders.ContainsKey("Connection") &&
                    HttpHeaders["Connection"].ToLower().Contains("keep-alive"))
                {
                    OutputStream.Write("Connection: keep-alive\n");
                    OutputStream.Write("Keep-Alive: timeout=30, max=100\n");
                }
                else
                {
                    OutputStream.Write("Connection: close\n");
                }

                OutputStream.Write("\n");
            }
            catch (Exception e)
            {
                string logMethodName = methodName ?? new System.Diagnostics.StackTrace().GetFrame(1).GetMethod().Name;
                Log.WriteLine(LogLevel.Error, "{0} exception: {1}", logMethodName, e.Message);
            }
        }

        public static bool IsSiteIcon(string url)
        {
            int query = url.IndexOf('?');
            string path = query >= 0 ? url.Substring(0, query) : url;
            return path == "/favicon.ico" || path == "/icon-192.png" || path == "/apple-touch-icon.png" ||
                   path == "/apple-touch-icon-precomposed.png";
        }

        public void WriteSuccess(string contentType = "text/xml", bool isGZip = false, bool noCache = false, string cacheControl = null)
        {
            string headers = "Content-Type: " + contentType;
            if (isGZip) headers += "\nContent-Encoding: gzip";
            if (noCache) headers += "\nCache-Control: no-cache";
            else if (cacheControl != null) headers += "\nCache-Control: " + cacheControl;
            WriteHttpResponse("200 OK", headers, "WriteSuccess", true);
        }

        public void WriteFailure()
        {
            WriteHttpResponse("404 Bad request");
        }

        public void WriteNotAuthorized()
        {
            WriteHttpResponse("401 Unauthorized", "WWW-Authenticate: Basic realm=TinyOPDS");
        }

        public void WriteForbidden()
        {
            WriteHttpResponse("403 Forbidden");
        }

        public void WriteBadRequest()
        {
            WriteHttpResponse("400 Bad Request");
        }

        public void WriteMethodNotAllowed()
        {
            WriteHttpResponse("405 Method Not Allowed");
        }
    }

    /// <summary>
    /// Server statistics class
    /// </summary>
    public class Statistics
    {
        public event EventHandler StatisticsUpdated;
        private volatile int booksSent = 0;
        private volatile int imagesSent = 0;
        private volatile int getRequests = 0;
        private volatile int postRequests = 0;
        private volatile int successfulLoginAttempts = 0;
        private volatile int wrongLoginAttempts = 0;

        public int BooksSent { get { return booksSent; } set { booksSent = value; StatisticsUpdated?.Invoke(this, null); } }
        public int ImagesSent { get { return imagesSent; } set { imagesSent = value; StatisticsUpdated?.Invoke(this, null); } }
        public int GetRequests { get { return getRequests; } set { getRequests = value; StatisticsUpdated?.Invoke(this, null); } }
        public int PostRequests { get { return postRequests; } set { postRequests = value; StatisticsUpdated?.Invoke(this, null); } }
        public int SuccessfulLoginAttempts { get { return successfulLoginAttempts; } set { successfulLoginAttempts = value; StatisticsUpdated?.Invoke(this, null); } }
        public int WrongLoginAttempts { get { return wrongLoginAttempts; } set { wrongLoginAttempts = value; StatisticsUpdated?.Invoke(this, null); } }
        public int UniqueClientsCount { get { return uniqueClients.Count; } }
        public int BannedClientsCount
        {
            get
            {
                lock (HttpProcessor.bannedLock)
                {
                    return HttpProcessor.BannedClients.Count(client => client.Value.IsBanned);
                }
            }
        }

        public void AddClient(string clientHash, string username = null)
        {
            lock (uniqueClients)
            {
                string key = !string.IsNullOrEmpty(username) ? "user:" + username : "ip:" + clientHash;
                uniqueClients[key] = true;
            }
        }

        private readonly Dictionary<string, bool> uniqueClients = new Dictionary<string, bool>();

        public void Clear()
        {
            booksSent = imagesSent = getRequests = postRequests = successfulLoginAttempts = wrongLoginAttempts = 0;
            lock (uniqueClients)
            {
                uniqueClients.Clear();
            }
            StatisticsUpdated?.Invoke(this, null);
        }

        public void IncrementBooksSent()
        {
            Interlocked.Increment(ref booksSent);
            StatisticsUpdated?.Invoke(this, null);
        }

        public void IncrementImagesSent()
        {
            Interlocked.Increment(ref imagesSent);
            StatisticsUpdated?.Invoke(this, null);
        }

        public void IncrementGetRequests()
        {
            Interlocked.Increment(ref getRequests);
            StatisticsUpdated?.Invoke(this, null);
        }

        public void IncrementPostRequests()
        {
            Interlocked.Increment(ref postRequests);
            StatisticsUpdated?.Invoke(this, null);
        }

        public void IncrementSuccessfulLoginAttempts()
        {
            Interlocked.Increment(ref successfulLoginAttempts);
            StatisticsUpdated?.Invoke(this, null);
        }

        public void IncrementWrongLoginAttempts()
        {
            Interlocked.Increment(ref wrongLoginAttempts);
            StatisticsUpdated?.Invoke(this, null);
        }
    }

    /// <summary>
    /// Simple HTTP server with connection pooling and enhanced error handling
    /// </summary>
    public abstract class HttpServer
    {
        protected int port;
        protected int timeout;
        protected IPAddress interfaceIP = IPAddress.Any;
        private TcpListener listener;
        internal bool isActive = false;
        public bool IsActive { get { return isActive; } }
        public Exception ServerException = null;
        public AutoResetEvent ServerReady = null;
        public static Statistics ServerStatistics = new Statistics();

        private bool isIdle = true;
        private TimeSpan idleTimeout = TimeSpan.FromMinutes(10);
        public bool IsIdle { get { return isIdle; } }

        private readonly SemaphoreSlim connectionSemaphore;
        private const int MAX_CONCURRENT_CONNECTIONS = 100;
        private const int SOCKET_BUFFER_SIZE = 1024 * 512;
        private const int IDLE_CHECK_INTERVAL = 600;

        public HttpServer(int Port, int Timeout = 10000)
        {
            port = Port;
            timeout = Timeout;
            ServerReady = new AutoResetEvent(false);
            connectionSemaphore = new SemaphoreSlim(MAX_CONCURRENT_CONNECTIONS, MAX_CONCURRENT_CONNECTIONS);
            ServerStatistics.Clear();
        }

        public HttpServer(IPAddress InterfaceIP, int Port, int Timeout = 10000)
        {
            interfaceIP = InterfaceIP;
            port = Port;
            timeout = Timeout;
            ServerReady = new AutoResetEvent(false);
            connectionSemaphore = new SemaphoreSlim(MAX_CONCURRENT_CONNECTIONS, MAX_CONCURRENT_CONNECTIONS);
            ServerStatistics.Clear();
        }

        ~HttpServer()
        {
            StopServer();
        }

        public virtual void StopServer()
        {
            isActive = false;
            if (listener != null)
            {
                listener.Stop();
                listener = null;
            }
            if (ServerReady != null)
            {
                ServerReady.Dispose();
                ServerReady = null;
            }
            connectionSemaphore?.Dispose();
        }

        /// <summary>
        /// Server listener with connection throttling
        /// </summary>
        public void Listen()
        {
            DateTime requestTime = DateTime.Now;
            ServerException = null;
            Timer idleTimer = null;
            try
            {
                listener = new TcpListener(interfaceIP, port);
                listener.Start();
                isActive = true;
                ServerReady.Set();

                idleTimer = new Timer(_ =>
                {
                    if (isActive && DateTime.Now.Subtract(requestTime) > idleTimeout)
                        isIdle = true;
                }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

                while (isActive)
                {
                    TcpClient socket;
                    try
                    {
                        socket = listener.AcceptTcpClient();
                    }
                    catch (SocketException) when (!isActive)
                    {
                        break;
                    }
                    catch (ObjectDisposedException) when (!isActive)
                    {
                        break;
                    }

                    socket.SendTimeout = socket.ReceiveTimeout = timeout;
                    socket.SendBufferSize = SOCKET_BUFFER_SIZE;
                    socket.NoDelay = true;

                    isIdle = false;
                    requestTime = DateTime.Now;

                    ThreadPool.QueueUserWorkItem(ProcessConnectionWithThrottling, socket);
                }
            }
            catch (Exception e)
            {
                if (isActive)
                {
                    Log.WriteLine(LogLevel.Error, ".Listen() exception: {0}", e.Message);
                    ServerException = e;
                }
                isActive = false;
                ServerReady?.Set();
            }
            finally
            {
                idleTimer?.Dispose();
                isActive = false;
            }
        }

        private void ProcessConnectionWithThrottling(object socketObj)
        {
            TcpClient socket = (TcpClient)socketObj;
            HttpProcessor processor = null;

            try
            {
                connectionSemaphore?.Wait();

                processor = new HttpProcessor(socket, this);
                processor.Process();
            }
            finally
            {
                try
                {
                    processor?.Dispose();
                    connectionSemaphore?.Release();
                }
                catch { }
            }
        }

        /// <summary>
        /// Abstract method to handle GET request
        /// </summary>
        /// <param name="processor"></param>
        public abstract void HandleGETRequest(HttpProcessor processor);

        /// <summary>
        /// Abstract method to handle POST request
        /// </summary>
        /// <param name="processor"></param>
        /// <param name="inputData"></param>
        public abstract void HandlePOSTRequest(HttpProcessor processor, StreamReader inputData);
    }
}