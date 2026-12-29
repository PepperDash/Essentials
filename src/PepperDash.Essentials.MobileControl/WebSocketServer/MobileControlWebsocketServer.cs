using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Crestron.SimplSharp;
using Crestron.SimplSharp.WebScripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Crypto.Prng;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Core.Web;
using PepperDash.Essentials.RoomBridges;
using PepperDash.Essentials.WebApiHandlers;
using Serilog.Events;
using WebSocketSharp;
using WebSocketSharp.Net;
using WebSocketSharp.Server;


namespace PepperDash.Essentials.WebSocketServer
{
    /// <summary>
    /// Represents a MobileControlWebsocketServer
    /// </summary>
    public class MobileControlWebsocketServer : EssentialsDevice
    {
        private readonly string userAppPath = Global.FilePathPrefix + "mcUserApp" + Global.DirectorySeparator;

        private readonly string localConfigFolderName = "_local-config";

        private readonly string appConfigFileName = "_config.local.json";
        private readonly string appConfigCsFileName = "_config.cs.json";

        private const string certificatePassword = PepperDash.Core.Web.ProcessorCertificate.Password;

        /// <summary>
        /// Where the key is the join token and the value is the room key
        /// </summary>
        //private Dictionary<string, JoinToken> _joinTokens;

        private HttpServer _server;

        /// <summary>
        /// Gets the HttpServer instance
        /// </summary>
        public HttpServer Server => _server;

        /// <summary>
        /// Gets the collection of UI client contexts
        /// </summary>
        public Dictionary<string, UiClientContext> UiClientContexts { get; private set; }

        private readonly ConcurrentDictionary<string, UiClient> uiClients = new ConcurrentDictionary<string, UiClient>();

        /// <summary>
        /// Per-client transmit queues, used when <see cref="UsePerClientQueues"/> is on. Lazy so that
        /// only one queue (and send task) is ever created per client, even if two threads race to
        /// send its first message.
        /// </summary>
        private readonly ConcurrentDictionary<string, Lazy<ClientTransmitQueue>> clientQueues =
            new ConcurrentDictionary<string, Lazy<ClientTransmitQueue>>();

        /// <summary>
        /// Stores pending client registrations using composite key: token-clientId
        /// This ensures the correct client ID is matched even when connections establish out of order
        /// </summary>
        private readonly ConcurrentDictionary<string, string> pendingClientRegistrations = new ConcurrentDictionary<string, string>();

        /// <summary>
        /// Stores pending client registrations with timestamp for legacy clients
        /// Key is token, Value is list of (clientId, timestamp) tuples
        /// Most recent registration is used to handle duplicate join requests
        /// </summary>
        private readonly ConcurrentDictionary<string, ConcurrentBag<(string clientId, DateTime timestamp)>> legacyClientRegistrations = new ConcurrentDictionary<string, ConcurrentBag<(string, DateTime)>>();

        /// <summary>
        /// Gets the collection of UI clients
        /// </summary>
        public IReadOnlyDictionary<string, UiClient> UiClients => uiClients;

        private readonly MobileControlSystemController _parent;

        private WebSocketServerSecretProvider _secretProvider;

        private ServerTokenSecrets _secret;

        private static readonly HttpClient LogClient = new HttpClient();

        private string SecretProviderKey
        {
            get
            {
                return string.Format("{0}:{1}-tokens", Global.ControlSystem.ProgramNumber, Key);
            }
        }

        // Null when the processor cannot say, which it cannot for a while after a power cut
        private string LanIpAddress => ProcessorEthernetInfo.GetLanIpAddress();

        private readonly ProcessorAddresses _addresses = new ProcessorAddresses(
            ProcessorEthernetInfo.GetLanIpAddress,
            ProcessorEthernetInfo.GetCsLanIpAddress,
            ProcessorEthernetInfo.GetCsLanSubnetMask);

        private System.Net.IPAddress csIpAddress => _addresses.ControlSubnet;

        private System.Net.IPAddress csSubnetMask => _addresses.ControlSubnetMask;

        // How often to look for an address that is not known yet, and for one that has changed
        private static readonly TimeSpan AddressWait = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan AddressRecheck = TimeSpan.FromSeconds(30);

        private System.Threading.Timer _addressTimer;

        private readonly AppConfigFile _lanConfigFile;

        private readonly AppConfigFile _csConfigFile;

        /// <summary>
        /// The path for the WebSocket messaging
        /// </summary>
        private readonly string _wsPath = "/mc/api/ui/join/";

        /// <summary>
        /// Gets the WebSocket path
        /// </summary>
        public string WsPath => _wsPath;

        /// <summary>
        /// The path to the location of the files for the user app (single page Angular app)
        /// </summary>
        private readonly string _appPath = string.Format("{0}mcUserApp", Global.FilePathPrefix);

        /// <summary>
        /// The base HREF that the user app uses
        /// </summary>
        private string _userAppBaseHref = "/mc/app";

        /// <summary>
        /// Gets or sets the Port
        /// </summary>
        public int Port { get; private set; }

        /// <summary>
        /// Gets the HTTP scheme to use for generated URLs, based on whether the direct server is configured as secure
        /// </summary>
        private string HttpScheme => _parent.Config.DirectServer.Secure ? "https" : "http";

        /// <summary>
        /// Gets the WebSocket scheme to use for generated URLs, based on whether the direct server is configured as secure
        /// </summary>
        private string WsScheme => _parent.Config.DirectServer.Secure ? "wss" : "ws";

        /// <summary>
        /// Gets the user app URL prefix
        /// </summary>
        public string UserAppUrlPrefix
        {
            get
            {
                return string.Format("{0}://{1}:{2}{3}?token=",
                    HttpScheme,
                    LanIpAddress ?? "[processor_ip_address]",
                    Port,
                    _userAppBaseHref);

            }
        }

        /// <summary>
        /// Gets the count of connected UI clients
        /// </summary>
        public int ConnectedUiClientsCount
        {
            get
            {
                return uiClients.Values.Where(c => c.Context.WebSocket.IsAlive).Count();
            }
        }

        /// <summary>
        /// Initializes a new instance of the MobileControlWebsocketServer class.
        /// </summary>
        public MobileControlWebsocketServer(string key, int customPort, MobileControlSystemController parent)
            : base(key)
        {
            _parent = parent;

            // Set the default port to be 50000 plus the slot number of the program
            Port = 50000 + (int)Global.ControlSystem.ProgramNumber;

            if (customPort != 0)
            {
                Port = customPort;
            }

            if (parent.Config.DirectServer.AutomaticallyForwardPortToCSLAN == true)
            {
                try
                {
                    this.LogInformation("Automatically forwarding port {port} to CS LAN", Port);

                    var csAdapterId = CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetCSAdapter);
                    var csIp = CrestronEthernetHelper.GetEthernetParameter(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_CURRENT_IP_ADDRESS, csAdapterId);

                    var result = CrestronEthernetHelper.AddPortForwarding((ushort)Port, (ushort)Port, csIp, CrestronEthernetHelper.ePortMapTransport.TCP);

                    if (result != CrestronEthernetHelper.PortForwardingUserPatRetCodes.NoErr)
                    {
                        this.LogError("Error adding port forwarding: {error}", result);
                    }
                }
                catch (ArgumentException)
                {
                    this.LogInformation("This processor does not have a CS LAN", this);
                }
                catch (Exception ex)
                {
                    this.LogError("Error automatically forwarding port to CS LAN: {message}", ex.Message);
                    this.LogDebug(ex, "Stack Trace");
                }
            }

            _addresses.Refresh();

            if (_addresses.ControlSubnet == null && parent.Config.DirectServer.AutomaticallyForwardPortToCSLAN == false)
            {
                this.LogInformation("This processor does not have a CS LAN");
            }

            var configFolder = $"{userAppPath}{localConfigFolderName}{Global.DirectorySeparator}";

            _lanConfigFile = new AppConfigFile(configFolder + appConfigFileName, ProcessorEthernetInfo.GetLanIpAddress, RenderApplicationConfig);
            _csConfigFile = new AppConfigFile(configFolder + appConfigCsFileName, ProcessorEthernetInfo.GetCsLanIpAddress, RenderApplicationConfig);


            UiClientContexts = new Dictionary<string, UiClientContext>();

            //_joinTokens = new Dictionary<string, JoinToken>();

            if (Global.Platform == eDevicePlatform.Appliance)
            {
                AddConsoleCommands();
            }

            AddPreActivationAction(() => AddWebApiPaths());
        }

        private void AddWebApiPaths()
        {
            var apiServer = DeviceManager.AllDevices.OfType<EssentialsWebApi>().FirstOrDefault();

            if (apiServer == null)
            {
                this.LogInformation("No API Server available");
                return;
            }

            var routes = new List<HttpCwsRoute>
            {
                new HttpCwsRoute($"devices/{Key}/client")
                {
                    Name = "ClientHandler",
                    RouteHandler = new UiClientHandler(this)
                },
            };

            apiServer.AddRoute(routes);
        }

        private void AddConsoleCommands()
        {
            CrestronConsole.AddNewConsoleCommand(GenerateClientTokenFromConsole, "MobileAddUiClient", "Adds a client and generates a token. ? for more help", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(RemoveToken, "MobileRemoveUiClient", "Removes a client. ? for more help", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand((s) => PrintClientInfo(), "MobileGetClientInfo", "Displays the current client info", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(RemoveAllTokens, "MobileRemoveAllClients", "Removes all clients", ConsoleAccessLevelEnum.AccessOperator);
        }

        private struct AllowedNetwork
        {
            public byte[] Address;
            public int PrefixLength;
        }

        // null = no filtering configured
        private List<AllowedNetwork> _allowedNetworks;

        // Last time a rate-limited message was logged, keyed by message kind + source address
        private readonly ConcurrentDictionary<string, DateTime> _lastLogged = new ConcurrentDictionary<string, DateTime>();

        private static readonly TimeSpan _logInterval = TimeSpan.FromSeconds(60);

        private const int MaxLoggedPathLength = 200;

        private const int MaxRateLimitEntries = 512;

        /// <summary>
        /// Parses allowedClientNetworks. Invalid entries are logged and skipped.
        /// </summary>
        private void LoadAllowedNetworks()
        {
            var configured = _parent.Config.DirectServer.AllowedClientNetworks;

            if (configured == null || configured.Count == 0)
            {
                _allowedNetworks = null;
                return;
            }

            var parsed = new List<AllowedNetwork>();

            foreach (var entry in configured)
            {
                if (TryParseCidr(entry, out var network))
                {
                    parsed.Add(network);
                    continue;
                }

                this.LogWarning("Ignoring invalid allowedClientNetworks entry '{entry}'. Expected CIDR notation like 192.168.10.0/24", entry);
            }

            _allowedNetworks = parsed;

            this.LogInformation("Restricting HTTP clients to the Control Subnet, loopback and {count} configured network(s)", parsed.Count);
        }

        private static bool TryParseCidr(string value, out AllowedNetwork network)
        {
            network = default(AllowedNetwork);

            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var parts = value.Trim().Split('/');

            if (parts.Length > 2 || !System.Net.IPAddress.TryParse(parts[0], out var address))
            {
                return false;
            }

            var bytes = address.GetAddressBytes();
            var prefix = bytes.Length * 8;

            if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > bytes.Length * 8))
            {
                return false;
            }

            // Clients in ::ffff:a.b.c.d form are compared as IPv4, so store a mapped entry the same way or it never matches
            if (bytes.Length == 16 && prefix >= 96 && IsIPv4MappedBytes(bytes))
            {
                var v4 = new byte[4];
                Array.Copy(bytes, 12, v4, 0, 4);
                bytes = v4;
                prefix -= 96;
            }

            network = new AllowedNetwork { Address = bytes, PrefixLength = prefix };
            return true;
        }

        /// <summary>
        /// True for ::ffff:a.b.c.d, the form an IPv4 client takes on a dual-stack listener.
        /// </summary>
        private static bool IsIPv4MappedBytes(byte[] bytes)
        {
            for (var i = 0; i < 10; i++)
            {
                if (bytes[i] != 0)
                {
                    return false;
                }
            }

            return bytes[10] == 0xFF && bytes[11] == 0xFF;
        }

        private static bool IsInNetwork(byte[] remote, AllowedNetwork network)
        {
            if (remote.Length != network.Address.Length)
            {
                return false;
            }

            var fullBytes = network.PrefixLength / 8;
            var remainingBits = network.PrefixLength % 8;

            for (var i = 0; i < fullBytes; i++)
            {
                if (remote[i] != network.Address[i])
                {
                    return false;
                }
            }

            if (remainingBits == 0)
            {
                return true;
            }

            var mask = (byte)(0xFF << (8 - remainingBits));
            return (remote[fullBytes] & mask) == (network.Address[fullBytes] & mask);
        }

        /// <summary>
        /// True if the address is on the processor's Control Subnet. Unwraps an IPv4-mapped IPv6 address first, and
        /// only compares addresses of the same family, so an IPv6 client is never tested against the IPv4 Control
        /// Subnet (IsInSameSubnet throws on a length mismatch).
        /// </summary>
        private bool IsOnControlSubnet(System.Net.IPAddress remote)
        {
            if (remote == null || csIpAddress == null || csSubnetMask == null)
            {
                return false;
            }

            var bytes = remote.GetAddressBytes();
            if (bytes.Length == 16 && IsIPv4MappedBytes(bytes))
            {
                var v4 = new byte[4];
                Array.Copy(bytes, 12, v4, 0, 4);
                remote = new System.Net.IPAddress(v4);
            }

            return remote.AddressFamily == csIpAddress.AddressFamily && remote.IsInSameSubnet(csIpAddress, csSubnetMask);
        }

        /// <summary>
        /// True if a request from this address should be served.
        /// </summary>
        private bool IsClientAllowed(System.Net.IPAddress remote)
        {
            if (_allowedNetworks == null)
            {
                return true;
            }

            if (remote == null)
            {
                return false;
            }

            var bytes = remote.GetAddressBytes();

            // An IPv4 address can arrive as an IPv4-mapped IPv6 address (::ffff:a.b.c.d)
            if (bytes.Length == 16 && IsIPv4MappedBytes(bytes))
            {
                var v4 = new byte[4];
                Array.Copy(bytes, 12, v4, 0, 4);
                bytes = v4;
                remote = new System.Net.IPAddress(v4);
            }

            // After unwrapping: IsLoopback is false for ::ffff:127.0.0.1
            if (System.Net.IPAddress.IsLoopback(remote))
            {
                return true;
            }

            if (IsOnControlSubnet(remote))
            {
                return true;
            }

            foreach (var network in _allowedNetworks)
            {
                if (IsInNetwork(bytes, network))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The remote address, or null if the socket is already gone. Reading RemoteEndPoint on a connection the
        /// client has already reset throws SocketException ("The socket is not connected") from inside the HTTP
        /// stack - the ?. operator does not help, because the getter itself throws rather than returning null. A
        /// scanner that resets every connection would otherwise log one exception and stack trace per request.
        /// </summary>
        private static System.Net.IPAddress TryGetRemoteAddress(HttpListenerRequest req)
        {
            try
            {
                return req.RemoteEndPoint?.Address;
            }
            catch (System.Net.Sockets.SocketException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        /// <summary>
        /// Drops the connection without a response if the client is not allowed. Returns true if it was refused.
        /// </summary>
        private bool RejectIfNotAllowed(HttpListenerRequest req, HttpListenerResponse res)
        {
            var remote = TryGetRemoteAddress(req);

            if (IsClientAllowed(remote))
            {
                return false;
            }

            LogRateLimited("rejected", remote, () =>
                this.LogWarning("Refused HTTP request from {host}: not in the Control Subnet or allowedClientNetworks", remote));

            DropConnection(res);
            return true;
        }

        /// <summary>
        /// Closes the connection without writing a response.
        /// </summary>
        /// <remarks>
        /// Used for requests we are refusing. Writing even a short reply means a send on a socket the other end
        /// may already have reset, which throws from inside the HTTP stack (seen in the field as
        /// "Unable to write data to the transport connection: Connection reset by peer" from
        /// HttpListenerResponse.Close). Abort() writes nothing, so there is nothing to fail.
        /// </remarks>
        private void DropConnection(HttpListenerResponse res)
        {
            try
            {
                res.Abort();
            }
            catch (Exception ex)
            {
                // The connection is already gone, which is the outcome we wanted
                this.LogDebug("Exception dropping connection: {message}", ex.Message);
            }
        }

        /// <summary>
        /// Runs the log action at most once per interval for each (kind, address) pair, so that a scan
        /// producing hundreds of requests cannot flood the log.
        /// </summary>
        private void LogRateLimited(string kind, System.Net.IPAddress remote, Action log)
        {
            var key = kind + "|" + (remote?.ToString() ?? "unknown");
            var now = DateTime.UtcNow;

            // Check and update together, or a burst of concurrent requests from one source would each see a
            // stale timestamp and all log
            lock (_lastLogged)
            {
                if (_lastLogged.TryGetValue(key, out var last))
                {
                    // Seen recently: stay quiet until this source's window passes.
                    if (now - last < _logInterval)
                    {
                        return;
                    }
                }
                else if (_lastLogged.Count >= MaxRateLimitEntries)
                {
                    // Cache full. Drop only entries whose window has already passed - never an active one.
                    // Clearing the whole cache would reset every source's limit, so a scan from many
                    // addresses would fill it, flush it, and log all over again each cycle.
                    foreach (var expired in _lastLogged.Where(kv => now - kv.Value >= _logInterval).Select(kv => kv.Key).ToList())
                    {
                        _lastLogged.TryRemove(expired, out _);
                    }

                    // Still full means more than MaxRateLimitEntries distinct sources are inside their window
                    // right now. Suppress this new source rather than evict an active one.
                    if (_lastLogged.Count >= MaxRateLimitEntries)
                    {
                        return;
                    }
                }

                _lastLogged[key] = now;
            }

            log();
        }

        private static string TruncateForLog(string value)
        {
            if (value == null || value.Length <= MaxLoggedPathLength)
            {
                return value;
            }

            return value.Substring(0, MaxLoggedPathLength) + "...(" + value.Length + " chars)";
        }

        /// <summary>
        /// Requests that every ordinary browser makes and this server has never answered.
        /// </summary>
        /// <remarks>
        /// The app's index.html sets its own &lt;base&gt; from an inline script, but the browser's preload
        /// scanner requests ./assets/* first, relative to /mc/, so each page load asks for /mc/assets/* and gets a
        /// 404 before the real requests succeed under /mc/app/assets/. Browsers also ask for /favicon.ico. These
        /// are expected, so they are not logged as unrecognised paths.
        /// </remarks>
        private static bool IsBenignBrowserRequest(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            var queryStart = path.IndexOf('?');
            var withoutQuery = queryStart >= 0 ? path.Substring(0, queryStart) : path;

            return withoutQuery.StartsWith("/mc/assets/", StringComparison.Ordinal)
                || string.Equals(withoutQuery, "/favicon.ico", StringComparison.OrdinalIgnoreCase);
        }


        /// <summary>
        /// Initialize method
        /// </summary>
        /// <inheritdoc />
        protected override void Initialize()
        {
            try
            {
                base.Initialize();

                LoadAllowedNetworks();

                _server = new HttpServer(Port, _parent.Config.DirectServer.Secure);

                _server.OnGet += Server_OnGet;

                _server.OnOptions += Server_OnOptions;

                // Always subscribed so POST requests go through the allowlist; log forwarding is gated inside
                _server.OnPost += Server_OnPost;

                if (_parent.Config.DirectServer.Secure)
                {
                    this.LogInformation("Adding SSL Configuration to server");

                    // Configure in place rather than assigning a new ServerSslConfiguration:
                    // HttpServer.SslConfiguration is read-only in the websocket-sharp version
                    // this branch builds against. Reading it is only valid because the server
                    // above was constructed secure - it throws otherwise.
                    // The shared certificate's path for this platform: /user on a 4-series, the room's user
                    // folder on VC-4. It uses the runtime's separator, which is '/' on both (both are Linux);
                    // OpenSSL does not translate a Windows-style path, and the backslash form fails with
                    // "error:10000080:BIO routines::no such file" and takes the whole direct server down.
                    _server.SslConfiguration.ServerCertificate =
                        new X509Certificate2(PepperDash.Core.Web.ProcessorCertificate.FilePath, certificatePassword, X509KeyStorageFlags.EphemeralKeySet);
                    _server.SslConfiguration.ClientCertificateRequired = false;
                    _server.SslConfiguration.CheckCertificateRevocation = false;
                    _server.SslConfiguration.EnabledSslProtocols = SslProtocols.Tls12;
                }

                _server.Log.Output = (data, message) => Utilities.ConvertWebsocketLog(data, message, this);

                // setting to trace to allow logging level to be controlled by appdebug
                _server.Log.Level = LogLevel.Trace;

                CrestronEnvironment.ProgramStatusEventHandler += CrestronEnvironment_ProgramStatusEventHandler;

                _server.Start();

                if (_server.IsListening)
                {
                    this.LogInformation("Mobile Control WebSocket Server listening on port {port}", _server.Port);
                }

                CrestronEnvironment.ProgramStatusEventHandler += OnProgramStop;

                RetrieveSecret();

                CreateFolderStructure();

                AddClientsForTouchpanels();

                _addressTimer = new System.Threading.Timer(_ => CheckAddresses(), null, AddressWait, System.Threading.Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex)
            {
                this.LogError("Exception initializing direct server: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace");
            }
        }

        /// <summary>
        /// Set the internal logging level for the Websocket Server
        /// </summary>
        public void SetWebsocketLogLevel(LogLevel level)
        {
            CrestronConsole.ConsoleCommandResponse($"Setting direct server debug level to {level}", level.ToString());
            _server.Log.Level = level;
        }

        private void AddClientsForTouchpanels()
        {
            var touchpanels = DeviceManager.AllDevices
                .OfType<IMobileControlTouchpanelController>().Where(tp => tp.UseDirectServer);


            var touchpanelsToAdd = new List<IMobileControlTouchpanelController>();

            if (_secret != null)
            {
                // A secret file from an older version or edited by hand can hold an entry with no value or no key.
                var newTouchpanels = touchpanels.Where(tp => !_secret.Tokens.Any(t => string.Equals(t.Value?.TouchpanelKey, tp.Key, StringComparison.InvariantCultureIgnoreCase)));

                touchpanelsToAdd.AddRange(newTouchpanels);
            }
            else
            {
                touchpanelsToAdd.AddRange(touchpanels);
            }

            foreach (var client in touchpanelsToAdd)
            {
                var bridge = _parent.GetRoomBridge(client.DefaultRoomKey);
                if (bridge == null)
                {
                    this.LogWarning("Unable to find room with key: {defaultRoomKey}", client.DefaultRoomKey);
                    continue;
                }

                var (key, path) = GenerateClientToken(bridge, client.Key);

                if (key == null)
                {
                    this.LogWarning("Unable to generate a client for {clientKey}", client.Key);
                    continue;
                }
            }

            _addresses.Refresh();

            SetTouchpanelAppUrls(touchpanels);
        }

        /// <summary>
        /// Looks for an address the processor did not have when the program started, or one that has changed, and tells
        /// the touchpanels.
        /// </summary>
        private void CheckAddresses()
        {
            try
            {
                if (_addresses.Refresh())
                {
                    this.LogInformation("Processor addresses are now LAN {lanAddress}, CS LAN {csAddress}. Updating touchpanels",
                        _addresses.Lan, _addresses.ControlSubnet);

                    SetTouchpanelAppUrls(DeviceManager.AllDevices.OfType<IMobileControlTouchpanelController>().Where(tp => tp.UseDirectServer));
                }
            }
            catch (Exception ex)
            {
                this.LogError("Error checking the processor's addresses: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace");
            }

            try
            {
                _addressTimer?.Change(_addresses.Lan == null ? AddressWait : AddressRecheck, System.Threading.Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // The program is stopping
            }
        }

        private void SetTouchpanelAppUrls(IEnumerable<IMobileControlTouchpanelController> touchpanels)
        {
            var processorIp = _addresses.Lan ?? _addresses.ControlSubnet?.ToString();

            if (processorIp == null)
            {
                this.LogWarning("The processor does not have an IP address yet. Touchpanels will be sent their URL when it does");
                return;
            }

            if (_secret == null)
            {
                return;
            }

            foreach (var touchpanel in touchpanels.Select(tp =>
            {
                // Same guard as above: skip entries with no value or no key.
                var token = _secret.Tokens.FirstOrDefault((t) => string.Equals(t.Value?.TouchpanelKey, tp.Key, StringComparison.InvariantCultureIgnoreCase));

                var messenger = _parent.GetRoomBridge(tp.DefaultRoomKey);

                return new { token.Key, Touchpanel = tp, Messenger = messenger };
            }))
            {
                if (touchpanel.Key == null)
                {
                    this.LogWarning("Token for touchpanel {touchpanelKey} not found", touchpanel.Touchpanel.Key);
                    continue;
                }

                if (touchpanel.Messenger == null)
                {
                    this.LogWarning("Unable to find room messenger for {defaultRoomKey}", touchpanel.Touchpanel.DefaultRoomKey);
                    continue;
                }

                string ip = processorIp;

                if (_parent.Config.DirectServer.CSLanUiDeviceKeys != null && _parent.Config.DirectServer.CSLanUiDeviceKeys.Any(k => k.Equals(touchpanel.Touchpanel.Key, StringComparison.InvariantCultureIgnoreCase)) && csIpAddress != null)
                {
                    ip = csIpAddress.ToString();
                }

                var appUrl = $"{HttpScheme}://{ip}:{_parent.Config.DirectServer.Port}/mc/app?token={touchpanel.Key}";

                this.LogVerbose("Sending URL {appUrl} to touchpanel {touchpanelKey}", appUrl, touchpanel.Touchpanel.Key);

                touchpanel.Touchpanel.SetAppUrl(appUrl);
            }
        }

        private void OnProgramStop(eProgramStatusEventType programEventType)
        {
            switch (programEventType)
            {
                case eProgramStatusEventType.Stopping:
                    _addressTimer?.Dispose();
                    _server.Stop();
                    break;
            }
        }

        private void CreateFolderStructure()
        {
            if (!Directory.Exists(userAppPath))
            {
                Directory.CreateDirectory(userAppPath);
            }

            DeployMcUserAppZipIfPresent();

            if (!Directory.Exists($"{userAppPath}{localConfigFolderName}"))
            {
                Directory.CreateDirectory($"{userAppPath}{localConfigFolderName}");
            }

            // Used when a request for the configuration comes from the LAN
            if (!_lanConfigFile.Update())
            {
                this.LogWarning("The processor does not have a LAN IP address yet. The app configuration will be written when a client asks for it");
            }

            // Used when a request for the configuration comes from the CS LAN
            if (!_csConfigFile.Update())
            {
                this.LogDebug("This processor does not have a CS LAN address");
            }
        }

        private string RenderApplicationConfig(string processorIp) =>
            JsonConvert.SerializeObject(GetApplicationConfig(processorIp), Formatting.Indented);

        /// <summary>
        /// Checks the mcUserApp folder for a deployed zip bundle (e.g. dropped there directly by an
        /// SFTP deploy script or manual upload) and, if found, wipes the folder's existing contents
        /// (except the zip itself) and extracts the zip in its place. This allows a new touchpanel
        /// wrapper app build to be deployed just by copying a zip file into the already-existing
        /// mcUserApp folder, without needing to separately clear out the previous build first.
        /// </summary>
        private void DeployMcUserAppZipIfPresent()
        {
            string[] zipFiles;

            try
            {
                zipFiles = Directory.GetFiles(userAppPath, "*.zip", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                this.LogError("Error scanning {userAppPath} for a deployed mcUserApp zip file: {message}", userAppPath, ex.Message);
                this.LogDebug(ex, "Stack Trace");
                return;
            }

            if (zipFiles.Length == 0)
            {
                return;
            }

            if (zipFiles.Length > 1)
            {
                this.LogWarning("Multiple zip files found in {userAppPath}. Using the first one found: {zipFile}", userAppPath, zipFiles[0]);
            }

            var zipFilePath = zipFiles[0];

            try
            {
                this.LogInformation("Found mcUserApp deployment zip file {zipFile}. Clearing existing app contents and unzipping...", zipFilePath);

                // Remove everything currently in the folder except the zip file itself, so the new
                // build doesn't end up mixed in with stale files from a previous deployment.
                foreach (var entryPath in Directory.GetFileSystemEntries(userAppPath))
                {
                    if (string.Equals(entryPath, zipFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (Directory.Exists(entryPath))
                    {
                        Directory.Delete(entryPath, recursive: true);
                    }
                    else
                    {
                        File.Delete(entryPath);
                    }
                }

                var appRoot = Path.GetFullPath(userAppPath);
                if (!appRoot.EndsWith(Path.DirectorySeparatorChar.ToString()) &&
                    !appRoot.EndsWith(Path.AltDirectorySeparatorChar.ToString()))
                {
                    appRoot += Path.DirectorySeparatorChar;
                }

                using (var archive = ZipFile.OpenRead(zipFilePath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        var destinationPath = Path.Combine(userAppPath, entry.FullName);
                        var fullDest = Path.GetFullPath(destinationPath);

                        // Guard against "zip slip" - a malicious/corrupt archive entry trying to
                        // extract outside of the mcUserApp folder via ../ path segments.
                        if (!fullDest.StartsWith(appRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException($"Entry '{entry.FullName}' is trying to extract outside of the target directory.");
                        }

                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destinationPath);
                            continue;
                        }

                        var parentDir = Path.GetDirectoryName(destinationPath);
                        if (!string.IsNullOrEmpty(parentDir))
                        {
                            Directory.CreateDirectory(parentDir);
                        }

                        entry.ExtractToFile(destinationPath, overwrite: true);
                    }
                }

                File.Delete(zipFilePath);

                this.LogInformation("Successfully deployed mcUserApp from {zipFile}", Path.GetFileName(zipFilePath));
            }
            catch (Exception ex)
            {
                this.LogError("Error deploying mcUserApp zip file {zipFile}: {message}", zipFilePath, ex.Message);
                this.LogDebug(ex, "Stack Trace");
            }
        }

        private MobileControlApplicationConfig GetApplicationConfig(string processorIp)
        {
            try
            {
                var config = new MobileControlApplicationConfig
                {
                    ApiPath = string.Format("{0}://{1}:{2}/mc/api", HttpScheme, processorIp, _parent.Config.DirectServer.Port),
                    GatewayAppPath = "",
                    LogoPath = _parent.Config.ApplicationConfig?.LogoPath ?? "logo/logo.png",
                    EnableDev = _parent.Config.ApplicationConfig?.EnableDev ?? false,
                    IconSet = _parent.Config.ApplicationConfig?.IconSet ?? MCIconSet.GOOGLE,
                    LoginMode = _parent.Config.ApplicationConfig?.LoginMode ?? "room-list",
                    Modes = _parent.Config.ApplicationConfig?.Modes ?? new Dictionary<string, McMode>
                    {
                        {
                            "room-list",
                            new McMode {
                                ListPageText = "Please select your room",
                                LoginHelpText = "Please select your room from the list, then enter the code shown on the display.",
                                PasscodePageText = "Please enter the code shown on this room's display"
                            }
                        }
                    },
                    Logging = _parent.Config.ApplicationConfig?.Logging ?? false,
                    PartnerMetadata = _parent.Config.ApplicationConfig?.PartnerMetadata ?? new List<MobileControlPartnerMetadata>(),
                    LockoutMessagesByTouchpanel = _parent.Config.ApplicationConfig?.LockoutMessagesByTouchpanel ?? new Dictionary<string, MobileControlLockoutMessageOverride>(),
                    // App-specific settings Essentials doesn't model, passed through unchanged
                    AdditionalProperties = _parent.Config.ApplicationConfig?.AdditionalProperties != null
                        ? new Dictionary<string, JToken>(_parent.Config.ApplicationConfig.AdditionalProperties)
                        : null
                };

                return config;
            }
            catch (Exception ex)
            {
                this.LogError("Error getting application configuration: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace");

                return null;
            }
        }

        /// <summary>
        /// Attempts to retrieve secrets previously stored in memory
        /// </summary>
        private void RetrieveSecret()
        {
            try
            {
                // Add secret provider
                _secretProvider = new WebSocketServerSecretProvider(SecretProviderKey);

                // Check for existing secrets
                var secret = _secretProvider.GetSecret(SecretProviderKey);

                if (secret != null)
                {
                    Debug.LogMessage(LogEventLevel.Information, "Secret successfully retrieved", this);

                    // The secret document holds the server grant code and every paired touchpanel
                    // token, so it must never be logged. The line above already records success.

                    // populate the local secrets object
                    _secret = JsonConvert.DeserializeObject<ServerTokenSecrets>(secret.Value.ToString());

                    if (_secret != null && _secret.Tokens != null)
                    {
                        // populate the _uiClient collection
                        foreach (var token in _secret.Tokens)
                        {
                            if (token.Value == null)
                            {
                                this.LogWarning("Token value is null");
                                continue;
                            }

                            this.LogInformation("Adding token: {key} for room: {roomKey}", token.Key, token.Value.RoomKey);

                            if (UiClientContexts == null)
                            {
                                UiClientContexts = new Dictionary<string, UiClientContext>();
                            }

                            UiClientContexts.Add(token.Key, new UiClientContext(token.Value));
                        }
                    }

                    if (UiClientContexts.Count > 0)
                    {
                        this.LogInformation("Restored {uiClientCount} UiClients from secrets data", UiClientContexts.Count);

                        foreach (var client in UiClientContexts)
                        {
                            var key = client.Key;
                            var path = _wsPath + key;
                            var roomKey = client.Value.Token.RoomKey;

                            _server.AddWebSocketService(path, () =>
                            {
                                this.LogInformation("Building a UiClient with ID {id}", client.Value.Token.Id);
                                return BuildUiClient(roomKey, client.Value.Token, key);
                            });
                        }
                    }
                }
                else
                {
                    this.LogWarning("No secret found");
                }

                this.LogDebug("{uiClientCount} UiClients restored from secrets data", UiClientContexts.Count);
            }
            catch (Exception ex)
            {
                this.LogError("Exception retrieving secret: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace");
            }
        }

        /// <summary>
        /// UpdateSecret method
        /// </summary>
        public void UpdateSecret()
        {
            try
            {
                if (_secret == null)
                {
                    this.LogError("Secret is null");

                    _secret = new ServerTokenSecrets(string.Empty);
                }

                _secret.Tokens.Clear();

                foreach (var uiClientContext in UiClientContexts)
                {
                    _secret.Tokens.Add(uiClientContext.Key, uiClientContext.Value.Token);
                }

                var serializedSecret = JsonConvert.SerializeObject(_secret);

                _secretProvider.SetSecret(SecretProviderKey, serializedSecret);
            }
            catch (Exception ex)
            {
                this.LogError("Exception updating secret: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace");
            }
        }

        /// <summary>
        /// Generates a new token based on validating a room key and grant code passed in.  If valid, returns a token and adds a service to the server for that token's path
        /// </summary>
        /// <param name="s"></param>
        private void GenerateClientTokenFromConsole(string s)
        {
            if (s == "?" || string.IsNullOrEmpty(s))
            {
                CrestronConsole.ConsoleCommandResponse(@"[RoomKey] [GrantCode] Validates the room key against the grant code and returns a token for use in a UI client");
                return;
            }

            var values = s.Split(' ');

            if (values.Length < 2)
            {
                CrestronConsole.ConsoleCommandResponse("Invalid number of arguments.  Please provide a room key and a grant code");
                return;
            }


            var roomKey = values[0];
            var grantCode = values[1];

            var bridge = _parent.GetRoomBridge(roomKey);

            if (bridge == null)
            {
                CrestronConsole.ConsoleCommandResponse(string.Format("Unable to find room with key: {0}", roomKey));
                return;
            }

            var (token, path) = ValidateGrantCode(grantCode, bridge);

            if (token == null)
            {
                CrestronConsole.ConsoleCommandResponse("Grant Code is not valid");
                return;
            }

            CrestronConsole.ConsoleCommandResponse($"Added new WebSocket UiClient service at path: {path}");
            CrestronConsole.ConsoleCommandResponse($"Token: {token}");
        }

        /// <summary>
        /// Validates the grant code against the room key
        /// </summary>
        public (string, string) ValidateGrantCode(string grantCode, string roomKey)
        {
            var bridge = _parent.GetRoomBridge(roomKey);

            if (bridge == null)
            {
                this.LogWarning("Unable to find room with key: {roomKey}", roomKey);
                return (null, null);
            }

            return ValidateGrantCode(grantCode, bridge);
        }

        /// <summary>
        /// Validates the grant code against the room key
        /// </summary>
        public (string, string) ValidateGrantCode(string grantCode, MobileControlBridgeBase bridge)
        {
            // TODO: Authenticate grant code passed in
            // For now, we just generate a random guid as the token and use it as the ClientId as well
            var grantCodeIsValid = true;

            if (grantCodeIsValid)
            {
                if (_secret == null)
                {
                    _secret = new ServerTokenSecrets(grantCode);
                }

                return GenerateClientToken(bridge, "");
            }
            else
            {
                return (null, null);
            }
        }

        /// <summary>
        /// Generates a new client token for the specified bridge
        /// </summary>
        public (string, string) GenerateClientToken(MobileControlBridgeBase bridge, string touchPanelKey = "")
        {
            var key = Guid.NewGuid().ToString();

            var token = new JoinToken { Code = bridge.UserCode, RoomKey = bridge.RoomKey, Uuid = _parent.SystemUuid, TouchpanelKey = touchPanelKey };

            UiClientContexts.Add(key, new UiClientContext(token));

            var path = _wsPath + key;

            _server.AddWebSocketService(path, () =>
            {
                this.LogInformation("Building a UiClient with ID {id}", token.Id);
                return BuildUiClient(bridge.RoomKey, token, key);
            });

            this.LogInformation("Added new WebSocket UiClient for path: {path}", path);
            this.LogInformation("Token: {@token}", token);

            this.LogVerbose("{serviceCount} websocket services present", _server.WebSocketServices.Count);

            UpdateSecret();

            return (key, path);
        }

        private UiClient BuildUiClient(string roomKey, JoinToken token, string key)
        {
            // Get the most recent unused clientId for this token (legacy support)
            // New clients will override this ID in OnOpen with the validated query parameter value
            var clientId = "pending";
            if (legacyClientRegistrations.TryGetValue(key, out var registrations))
            {
                // Get most recent registration
                var sorted = registrations.OrderByDescending(r => r.timestamp).ToList();
                if (sorted.Any())
                {
                    clientId = sorted.First().clientId;
                    // Remove it from the bag
                    var newBag = new ConcurrentBag<(string, DateTime)>(sorted.Skip(1));
                    legacyClientRegistrations.TryUpdate(key, newBag, registrations);
                    this.LogVerbose("Assigned most recent legacy clientId {clientId} for token {token}", clientId, key);
                }
            }

            var c = new UiClient($"uiclient-{key}-{roomKey}-{clientId}", clientId, token.Token, token.TouchpanelKey);
            this.LogInformation("Constructing UiClient with key {key} and temporary ID (will be set from query param)", key);
            c.Controller = _parent;
            c.RoomKey = roomKey;
            c.TokenKey = key; // Store the URL token key for filtering
            c.Server = this; // Give UiClient access to server for ID registration

            // Don't add to uiClients yet - will be added in OnOpen after ID is set from query param

            c.ConnectionClosed += (o, a) =>
            {
                uiClients.TryRemove(a.ClientId, out _);
                RemoveClientQueue(a.ClientId);
                // Clean up any pending registrations for this token
                var keysToRemove = pendingClientRegistrations.Keys
                    .Where(k => k.StartsWith($"{key}-"))
                    .ToList();
                foreach (var k in keysToRemove)
                {
                    pendingClientRegistrations.TryRemove(k, out _);
                }

                // Clean up legacy registrations if empty
                if (legacyClientRegistrations.TryGetValue(key, out var legacyBag) && legacyBag.IsEmpty)
                {
                    legacyClientRegistrations.TryRemove(key, out _);
                }
            };
            return c;
        }

        /// <summary>
        /// Registers a UiClient with its validated client ID after WebSocket connection
        /// </summary>
        /// <param name="client">The UiClient to register</param>
        /// <param name="clientId">The validated client ID</param>
        /// <param name="tokenKey">The token key for validation</param>
        /// <returns>True if registration successful, false if validation failed</returns>
        public bool RegisterUiClient(UiClient client, string clientId, string tokenKey)
        {
            var registrationKey = $"{tokenKey}-{clientId}";

            // Verify this clientId was generated during a join request for this token
            if (!pendingClientRegistrations.TryRemove(registrationKey, out _))
            {
                this.LogWarning("Client attempted to connect with unregistered or expired clientId {clientId} for token {token}", clientId, tokenKey);
                return false;
            }

            // Registration is valid - add to active clients
            uiClients.AddOrUpdate(clientId, client, (id, existingClient) =>
            {
                this.LogWarning("Replacing existing client with duplicate id {id}", id);
                return client;
            });

            this.LogInformation("Successfully registered UiClient with ID {clientId} for token {token}", clientId, tokenKey);
            return true;
        }

        /// <summary>
        /// Updates a client's ID when a mismatch is detected between stored ID and message ID
        /// </summary>
        /// <param name="oldClientId">The current/old client ID</param>
        /// <param name="newClientId">The new client ID from the message</param>
        /// <param name="tokenKey">The token key for validation</param>
        /// <returns>True if update successful, false otherwise</returns>
        public bool UpdateClientId(string oldClientId, string newClientId, string tokenKey)
        {
            if (string.IsNullOrEmpty(oldClientId) || string.IsNullOrEmpty(newClientId))
            {
                this.LogWarning("Cannot update client ID with null or empty values");
                return false;
            }

            if (oldClientId == newClientId)
            {
                return true; // No update needed
            }

            // Verify the new clientId was registered for this token
            var registrationKey = $"{tokenKey}-{newClientId}";
            if (!pendingClientRegistrations.TryRemove(registrationKey, out _))
            {
                this.LogWarning("Cannot update to unregistered clientId {newClientId} for token {token}", newClientId, tokenKey);
                return false;
            }

            // Get the existing client
            if (!uiClients.TryRemove(oldClientId, out var client))
            {
                this.LogWarning("Cannot find client with old ID {oldClientId}", oldClientId);
                return false;
            }

            // Messages queued under the old ID can't be delivered once it changes; a queue for the new
            // ID is created on its first message. Removed after the client, so a message for the old ID
            // racing this sees no client and removes any queue it makes (see EnqueueForClient).
            RemoveClientQueue(oldClientId);

            // Update the client's ID
            client.UpdateId(newClientId);

            // Re-add with new ID
            if (!uiClients.TryAdd(newClientId, client))
            {
                // If add fails, try to restore old entry
                uiClients.TryAdd(oldClientId, client);
                client.UpdateId(oldClientId);
                this.LogError("Failed to update client ID from {oldClientId} to {newClientId}", oldClientId, newClientId);
                return false;
            }

            this.LogInformation("Successfully updated client ID from {oldClientId} to {newClientId}", oldClientId, newClientId);
            return true;
        }

        /// <summary>
        /// Registers a UiClient using legacy flow (for backwards compatibility with older clients)
        /// </summary>
        /// <param name="client">The UiClient to register</param>
        public void RegisterLegacyUiClient(UiClient client)
        {
            if (string.IsNullOrEmpty(client.Id))
            {
                this.LogError("Cannot register client with null or empty ID");
                return;
            }

            uiClients.AddOrUpdate(client.Id, client, (id, existingClient) =>
            {
                this.LogWarning("Replacing existing client with duplicate id {id} (legacy flow)", id);
                return client;
            });

            this.LogInformation("Successfully registered UiClient with ID {clientId} using legacy flow", client.Id);
        }

        /// <summary>
        /// Prints out the session data for each path
        /// </summary>
        public void PrintSessionData()
        {
            foreach (var path in _server.WebSocketServices.Paths)
            {
                this.LogInformation("Path: {path}", path);
                this.LogInformation("  Session Count: {sessionCount}", _server.WebSocketServices[path].Sessions.Count);
                this.LogInformation("  Active Session Count: {activeSessionCount}", _server.WebSocketServices[path].Sessions.ActiveIDs.Count());
                this.LogInformation("  Inactive Session Count: {inactiveSessionCount}", _server.WebSocketServices[path].Sessions.InactiveIDs.Count());
                this.LogInformation("  Active Clients:");
                foreach (var session in _server.WebSocketServices[path].Sessions.IDs)
                {
                    this.LogInformation("    Client ID: {id}", (_server.WebSocketServices[path].Sessions[session] as UiClient)?.Id);
                }
            }
        }

        /// <summary>
        /// Removes all clients from the server
        /// </summary>
        private void RemoveAllTokens(string s)
        {
            if (s == "?" || string.IsNullOrEmpty(s))
            {
                CrestronConsole.ConsoleCommandResponse(@"Remove all clients from the server.  To execute add 'confirm' to command");
                return;
            }

            if (s != "confirm")
            {
                CrestronConsole.ConsoleCommandResponse(@"To remove all clients, add 'confirm' to the command");
                return;
            }

            foreach (var client in UiClientContexts)
            {
                if (client.Value.Client != null && client.Value.Client.Context.WebSocket.IsAlive)
                {
                    client.Value.Client.Context.WebSocket.Close(CloseStatusCode.Normal, "Server Shutting Down");
                }

                var path = _wsPath + client.Key;
                if (_server.RemoveWebSocketService(path))
                {
                    CrestronConsole.ConsoleCommandResponse(string.Format("Client removed with token: {0}", client.Key));
                }
                else
                {
                    CrestronConsole.ConsoleCommandResponse(string.Format("Unable to remove client with token : {0}", client.Key));
                }
            }

            UiClientContexts.Clear();

            UpdateSecret();
        }

        /// <summary>
        /// Removes a client with the specified token value
        /// </summary>
        /// <param name="s"></param>
        private void RemoveToken(string s)
        {
            if (s == "?" || string.IsNullOrEmpty(s))
            {
                CrestronConsole.ConsoleCommandResponse(@"[token] Removes the client with the specified token value");
                return;
            }

            var key = s;

            if (UiClientContexts.ContainsKey(key))
            {
                var uiClientContext = UiClientContexts[key];

                if (uiClientContext.Client != null && uiClientContext.Client.Context.WebSocket.IsAlive)
                {
                    uiClientContext.Client.Context.WebSocket.Close(CloseStatusCode.Normal, "Token removed from server");
                }

                var path = _wsPath + key;
                if (_server.RemoveWebSocketService(path))
                {
                    UiClientContexts.Remove(key);

                    UpdateSecret();

                    CrestronConsole.ConsoleCommandResponse(string.Format("Client removed with token: {0}", key));
                }
                else
                {
                    CrestronConsole.ConsoleCommandResponse(string.Format("Unable to remove client with token : {0}", key));
                }
            }
            else
            {
                CrestronConsole.ConsoleCommandResponse(string.Format("Unable to find client with token: {0}", key));
            }
        }

        /// <summary>
        /// Prints out info about current client IDs
        /// </summary>
        private void PrintClientInfo()
        {
            CrestronConsole.ConsoleCommandResponse("Mobile Control UI Client Info:\r");

            CrestronConsole.ConsoleCommandResponse(string.Format("{0} clients found:\r", UiClientContexts.Count));

            foreach (var client in UiClientContexts)
            {
                CrestronConsole.ConsoleCommandResponse(string.Format("RoomKey: {0} Token: {1}\r", client.Value.Token.RoomKey, client.Key));
            }
        }

        private void CrestronEnvironment_ProgramStatusEventHandler(eProgramStatusEventType programEventType)
        {
            if (programEventType == eProgramStatusEventType.Stopping)
            {
                foreach (var client in UiClients.Values)
                {
                    if (client != null && client.Context.WebSocket.IsAlive)
                    {
                        client.Context.WebSocket.Close(CloseStatusCode.Normal, "Server Shutting Down");
                    }
                }

                StopServer();
            }
        }

        /// <summary>
        /// Adds headers to a response telling the client not to cache it. Some panel browsers hold on to
        /// a cached copy of the app and never re-request it, which leaves them running a stale build.
        /// </summary>
        /// <param name="res">The response to add the headers to</param>
        private static void AddNoCacheHeaders(HttpListenerResponse res)
        {
            res.AddHeader("Cache-Control", "no-cache, no-store, must-revalidate");
            res.AddHeader("Pragma", "no-cache");
            res.AddHeader("Expires", "0");
        }

        /// <summary>
        /// Handler for GET requests to server
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Server_OnGet(object sender, HttpRequestEventArgs e)
        {
            try
            {
                var req = e.Request;
                var res = e.Response;

                if (RejectIfNotAllowed(req, res))
                {
                    return;
                }

                res.ContentEncoding = Encoding.UTF8;

                res.AddHeader("Access-Control-Allow-Origin", "*");

                AddNoCacheHeaders(res);

                var path = req.RawUrl;
                var remote = TryGetRemoteAddress(req);

                // Source address included so a scan can be attributed to a host. Path is truncated
                // because a hostile request can carry an arbitrarily long one.
                this.LogVerbose("GET Request received at path: {path} from host {host}", TruncateForLog(path), remote);

                // Call for user app to join the room with a token
                if (path.StartsWith("/mc/api/ui/joinroom"))
                {
                    HandleJoinRequest(req, res);
                }
                // Call to get the server version
                else if (path.StartsWith("/mc/api/version"))
                {
                    HandleVersionRequest(res);
                }
                else if (path.StartsWith("/mc/app/logo"))
                {
                    HandleImageRequest(req, res);
                }
                // Call to serve the user app
                else if (path.StartsWith(_userAppBaseHref))
                {
                    HandleUserAppRequest(req, res, path);
                }
                else
                {
                    // All other paths. Browsers make a couple of these on every page load, so those are not
                    // logged at Information.
                    if (!IsBenignBrowserRequest(path))
                    {
                        LogRateLimited("unrecognised", remote, () =>
                            this.LogInformation("Unrecognised request path from {host}: {path}", remote, TruncateForLog(path)));
                    }

                    if (_parent.Config.DirectServer.DropUnrecognisedRequests == true)
                    {
                        // No reply: nothing legitimate asks for these paths, and a reply is a write that can
                        // fail on a connection the client has already reset
                        DropConnection(res);
                    }
                    else
                    {
                        res.StatusCode = 404;
                        res.Close();
                    }
                }
            }
            catch (Exception ex)
            {
                this.LogError("Exception in OnGet handler: {message}", ex.Message);
                this.LogDebug(ex, "Stack Trace");
            }
        }

        private async void Server_OnPost(object sender, HttpRequestEventArgs e)
        {
            try
            {
                var req = e.Request;
                var res = e.Response;

                if (RejectIfNotAllowed(req, res))
                {
                    return;
                }

                res.AddHeader("Access-Control-Allow-Origin", "*");

                AddNoCacheHeaders(res);

                var path = req.RawUrl;
                var remote = TryGetRemoteAddress(req);
                var ip = remote?.ToString();

                this.LogVerbose("POST Request received at path: {path} from host {host}", TruncateForLog(path), ip);

                if (path.StartsWith("/mc/api/log"))
                {
                    // The app posts here whether or not forwarding is on, so this is not an unwanted request.
                    // Acknowledged without reading the body, so a large or slow upload costs nothing when it is off.
                    if (!_parent.Config.DirectServer.Logging.EnableRemoteLogging)
                    {
                        res.StatusCode = 200;
                        res.Close();
                        return;
                    }

                    var body = new StreamReader(req.InputStream).ReadToEnd();

                    res.StatusCode = 200;
                    res.Close();

                    var logRequest = new HttpRequestMessage(HttpMethod.Post, $"http://{_parent.Config.DirectServer.Logging.Host}:{_parent.Config.DirectServer.Logging.Port}/logs")
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    };

                    logRequest.Headers.Add("x-pepperdash-host", ip);

                    await LogClient.SendAsync(logRequest);

                    this.LogVerbose("Log data sent to {host}:{port}", _parent.Config.DirectServer.Logging.Host, _parent.Config.DirectServer.Logging.Port);
                }
                else
                {
                    // Treated like an unrecognised GET: logged, then dropped or 404
                    LogRateLimited("unrecognised", remote, () =>
                        this.LogInformation("Unrecognised POST path from {host}: {path}", remote, TruncateForLog(path)));

                    if (_parent.Config.DirectServer.DropUnrecognisedRequests == true)
                    {
                        DropConnection(res);
                    }
                    else
                    {
                        res.StatusCode = 404;
                        res.Close();
                    }
                }
            }
            catch (Exception ex)
            {
                this.LogException(ex, "Caught an exception in the OnPost handler");
            }
        }

        private void Server_OnOptions(object sender, HttpRequestEventArgs e)
        {
            try
            {
                var res = e.Response;

                if (RejectIfNotAllowed(e.Request, res))
                {
                    return;
                }

                res.AddHeader("Access-Control-Allow-Origin", "*");
                res.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                res.AddHeader("Access-Control-Allow-Headers", "Content-Type, Accept, X-Requested-With, remember-me");

                AddNoCacheHeaders(res);

                res.StatusCode = 200;
                res.Close();
            }
            catch (Exception ex)
            {
                Debug.LogMessage(ex, "Caught an exception in the OnPost handler", this);
            }
        }

        /// <summary>
        /// Handle the request to join the room with a token
        /// </summary>
        /// <param name="req"></param>
        /// <param name="res"></param>
        private void HandleJoinRequest(HttpListenerRequest req, HttpListenerResponse res)
        {
            var qp = req.QueryString;
            var token = qp["token"];

            this.LogVerbose("Join Room Request with token: {token}", token);

            byte[] body;

            if (string.IsNullOrEmpty(token) || !UiClientContexts.TryGetValue(token, out UiClientContext clientContext))
            {
                var message = string.IsNullOrEmpty(token)
                    ? "Token is required"
                    : "Token invalid or has expired";
                res.StatusCode = string.IsNullOrEmpty(token) ? 400 : 401;
                res.ContentType = "application/json";
                this.LogVerbose("{message}", message);
                body = Encoding.UTF8.GetBytes(message);
                res.ContentLength64 = body.LongLength;
                res.Close(body, true);
                return;
            }

            var bridge = _parent.GetRoomBridge(clientContext.Token.RoomKey);

            if (bridge == null)
            {
                var message = string.Format("Unable to find bridge with key: {0}", clientContext.Token.RoomKey);
                res.StatusCode = 404;
                res.ContentType = "application/json";
                this.LogVerbose("{message}", message);
                body = Encoding.UTF8.GetBytes(message);
                res.ContentLength64 = body.LongLength;
                res.Close(body, true);
                return;
            }

            res.StatusCode = 200;
            res.ContentType = "application/json";

            var devices = DeviceManager.GetDevices();
            Dictionary<string, DeviceInterfaceInfo> deviceInterfaces = new Dictionary<string, DeviceInterfaceInfo>();

            foreach (var device in devices)
            {
                var interfaces = device?.GetType().GetInterfaces().Select((i) => i.Name).ToList() ?? new List<string>();

                deviceInterfaces.Add(device.Key, new DeviceInterfaceInfo
                {
                    Key = device.Key,
                    Name = (device as IKeyName)?.Name ?? "",
                    Interfaces = interfaces
                });
            }

            // Generate a client ID for this join request
            var clientId = $"{Utilities.GetNextClientId()}";
            var now = DateTime.UtcNow;

            // Store in pending registrations for new clients that send clientId via query param
            var registrationKey = $"{token}-{clientId}";
            pendingClientRegistrations.TryAdd(registrationKey, clientId);

            // For legacy clients, store with timestamp instead of FIFO queue
            var legacyBag = legacyClientRegistrations.GetOrAdd(token, _ => new ConcurrentBag<(string, DateTime)>());
            legacyBag.Add((clientId, now));

            this.LogVerbose("Assigning ClientId: {clientId} for token: {token} at {timestamp}", clientId, token, now);

            // Construct WebSocket URL with clientId query parameter
            var processorAddress = LanIpAddress ?? req.Url?.Host;
            var wsUrl = $"{WsScheme}://{processorAddress}:{Port}{_wsPath}{token}?clientId={clientId}";

            // Construct the response object
            JoinResponse jRes = new JoinResponse
            {
                ClientId = clientId,
                RoomKey = bridge.RoomKey,
                SystemUuid = _parent.SystemUuid,
                RoomUuid = _parent.SystemUuid,
                Config = _parent.GetConfigWithPluginVersion(),
                CodeExpires = new DateTime().AddYears(1),
                UserCode = bridge.UserCode,
                UserAppUrl = string.Format("{0}://{1}:{2}/mc/app",
                HttpScheme,
                processorAddress,
                Port),
                WebSocketUrl = wsUrl,
                EnableDebug = false,
                DeviceInterfaceSupport = deviceInterfaces
            };

            // Serialize to JSON and convert to Byte[]
            var json = JsonConvert.SerializeObject(jRes);
            body = Encoding.UTF8.GetBytes(json);
            res.ContentLength64 = body.LongLength;

            // Send the response
            res.Close(body, true);
        }

        /// <summary>
        /// Handles a server version request
        /// </summary>
        /// <param name="res"></param>
        private void HandleVersionRequest(HttpListenerResponse res)
        {
            res.StatusCode = 200;
            res.ContentType = "application/json";
            var version = new Version() { ServerVersion = _parent.GetConfigWithPluginVersion().RuntimeInfo.PluginVersion };
            var message = JsonConvert.SerializeObject(version);
            this.LogVerbose("{message}", message);

            var body = Encoding.UTF8.GetBytes(message);
            res.ContentLength64 = body.LongLength;
            res.Close(body, true);
        }

        /// <summary>
        /// Handler to return images requested by the user app
        /// </summary>
        /// <param name="req"></param>
        /// <param name="res"></param>
        private void HandleImageRequest(HttpListenerRequest req, HttpListenerResponse res)
        {
            var path = req.RawUrl;

            Debug.LogMessage(LogEventLevel.Verbose, "Requesting Image: {0}", this, path);

            // Served from the program's own slot-specific folder (e.g. /user/program2/logo/) via
            // the Mobile Control direct server, rather than the processor's CWS /html/ webserver.
            var imageBasePath = Global.FilePathPrefix + "logo" + Global.DirectorySeparator;

            // Path.GetFileName strips any directory components (including URL-decoded traversal
            // sequences like "..") so only a bare filename within imageBasePath can ever be read.
            var image = Path.GetFileName(Uri.UnescapeDataString(path.Split('?')[0]));

            var filePath = imageBasePath + image;

            Debug.LogMessage(LogEventLevel.Verbose, "Retrieving Image: {0}", this, filePath);

            if (File.Exists(filePath))
            {
                if (filePath.EndsWith(".png"))
                {
                    res.ContentType = "image/png";
                }
                else if (filePath.EndsWith(".jpg"))
                {
                    res.ContentType = "image/jpeg";
                }
                else if (filePath.EndsWith(".gif"))
                {
                    res.ContentType = "image/gif";
                }
                else if (filePath.EndsWith(".svg"))
                {
                    res.ContentType = "image/svg+xml";
                }
                byte[] contents = File.ReadAllBytes(filePath);
                res.ContentLength64 = contents.LongLength;
                try
                {
                    res.Close(contents, true);
                }
                catch (IOException ex)
                {
                    // Client disconnected (e.g. panel refreshed/navigated away) before the response could be
                    // fully written. This is a benign, expected condition, not an application error.
                    this.LogVerbose("Client disconnected before image response could be sent: {message}", ex.Message);
                }
            }
            else
            {
                res.StatusCode = (int)HttpStatusCode.NotFound;
                res.Close();
            }
        }

        /// <summary>
        /// Handles requests to serve files for the Angular single page app
        /// </summary>
        /// <param name="req"></param>
        /// <param name="res"></param>
        /// <param name="path"></param>
        private void HandleUserAppRequest(HttpListenerRequest req, HttpListenerResponse res, string path)
        {
            this.LogVerbose("Requesting User app file");

            string filePath = path.Split('?')[0];

            // remove the token from the path if found
            //string filePath = path.Replace(string.Format("?token={0}", token), "");

            // if there's no file suffix strip any extra path data after the base href
            // Note: this used to be `_userAppBaseHref += "/"` inside the condition, which silently appended a
            // slash to the shared field the first time it was evaluated and changed every later request's
            // path handling. Compare against a copy instead.
            if (filePath != _userAppBaseHref && !filePath.Contains(".") && (!filePath.EndsWith(_userAppBaseHref) || !filePath.EndsWith(_userAppBaseHref + "/")))
            {
                var suffix = filePath.Substring(_userAppBaseHref.Length, filePath.Length - _userAppBaseHref.Length);
                if (suffix != "/")
                {
                    filePath = filePath.Replace(suffix, "");
                }
            }

            // swap the base href prefix for the file path prefix
            filePath = filePath.Replace(_userAppBaseHref, _appPath);

            this.LogVerbose("filepath: {filePath}", filePath);


            // append index.html if no specific file is specified
            if (!filePath.Contains("."))
            {
                if (filePath.EndsWith("/"))
                {
                    filePath += "index.html";
                }
                else
                {
                    filePath += "/index.html";
                }
            }

            // Set ContentType based on file type. Use filePath so query params do not break extension checks.
            if (filePath.EndsWith(".html"))
            {
                this.LogVerbose("Client requesting User App");

                res.ContentType = "text/html";
            }
            else if (filePath.EndsWith(".js"))
            {
                res.ContentType = "application/javascript";
            }
            else if (filePath.EndsWith(".css"))
            {
                res.ContentType = "text/css";
            }
            else if (filePath.EndsWith(".json"))
            {
                res.ContentType = "application/json";
            }
            else if (filePath.EndsWith(".svg"))
            {
                res.ContentType = "image/svg+xml";
            }
            else if (filePath.EndsWith(".png"))
            {
                res.ContentType = "image/png";
            }
            else if (filePath.EndsWith(".jpg") || filePath.EndsWith(".jpeg"))
            {
                res.ContentType = "image/jpeg";
            }
            else if (filePath.EndsWith(".gif"))
            {
                res.ContentType = "image/gif";
            }
            else if (filePath.EndsWith(".webp"))
            {
                res.ContentType = "image/webp";
            }
            else if (filePath.EndsWith(".ico"))
            {
                res.ContentType = "image/x-icon";
            }

            this.LogVerbose("Attempting to serve file: {filePath}", filePath);

            var remoteIp = TryGetRemoteAddress(req);

            // Check if the request is coming from the CS LAN and if so, send the CS config instead of the LAN config
            if (IsOnControlSubnet(remoteIp) && filePath.Contains(appConfigFileName))
            {
                filePath = filePath.Replace(appConfigFileName, appConfigCsFileName);
            }

            var configFile = filePath.EndsWith(appConfigCsFileName) ? _csConfigFile
                : filePath.EndsWith(appConfigFileName) ? _lanConfigFile
                : null;

            byte[] contents;
            if (configFile != null && configFile.Read(req.Url?.Host) is byte[] config)
            {
                contents = config;
            }
            else if (File.Exists(filePath))
            {
                this.LogVerbose("File found: {filePath}", filePath);
                contents = File.ReadAllBytes(filePath);
            }
            else
            {
                this.LogWarning("File not found: {filePath}", filePath);
                res.StatusCode = (int)HttpStatusCode.NotFound;
                res.Close();
                return;
            }

            res.ContentLength64 = contents.LongLength;
            try
            {
                res.Close(contents, true);
            }
            catch (IOException ex)
            {
                // Client disconnected (e.g. panel refreshed/navigated away, or made a duplicate request)
                // before the response could be fully written. This is a benign, expected condition
                // (e.g. a "Broken pipe" IOException), not an application error worth logging at Error level.
                this.LogVerbose("Client disconnected before user app response could be sent: {message}", ex.Message);
            }
        }

        /// <summary>
        /// StopServer method
        /// </summary>
        public void StopServer()
        {
            this.LogVerbose("Stopping WebSocket Server");
            _server.Stop(CloseStatusCode.Normal, "Server Shutting Down");
        }

        /// <summary>
        /// Whether each client has its own transmit queue (<c>directServer.perClientQueues</c>).
        /// </summary>
        public bool UsePerClientQueues => _parent.Config.DirectServer?.PerClientQueues == true;

        /// <summary>
        /// Queues a message for one client's own transmit task. Never blocks.
        /// </summary>
        public void EnqueueToClient(string clientId, OutboundClientMessage message)
        {
            if (clientId == null)
            {
                return;
            }

            if (!uiClients.ContainsKey(clientId))
            {
                this.LogWarning("Unable to find client with ID: {clientId}", clientId);
                return;
            }

            EnqueueForClient(clientId, message);
        }

        /// <summary>
        /// Queues a message for every connected client's own transmit task. Never blocks.
        /// </summary>
        public void EnqueueToAllClients(OutboundClientMessage message)
        {
            foreach (var client in uiClients)
            {
                if (!IsOpen(client.Value))
                {
                    continue;
                }

                EnqueueForClient(client.Key, message);
            }
        }

        /// <summary>
        /// Most messages a client's queue holds. A client this far behind has stopped reading; it is
        /// disconnected rather than left to grow its queue without limit, and resyncs when it reconnects.
        /// </summary>
        private const int ClientQueueCapacity = 1000;

        private void EnqueueForClient(string clientId, OutboundClientMessage message)
        {
            var queue = GetClientQueue(clientId);
            queue.Value.Enqueue(message);

            // The client may have disconnected after the caller found it, and its cleanup may have run
            // before GetClientQueue made this queue. Nothing would remove it then, so remove it here.
            if (!uiClients.ContainsKey(clientId))
            {
                RemoveClientQueue(clientId, queue);
            }
        }

        private Lazy<ClientTransmitQueue> GetClientQueue(string clientId) =>
            clientQueues.GetOrAdd(clientId, id => new Lazy<ClientTransmitQueue>(() => new ClientTransmitQueue(
                send: payload =>
                {
                    // Look the client up at send time, so a reconnect or ID change is picked up.
                    if (uiClients.TryGetValue(id, out var client))
                    {
                        client.Context.WebSocket.Send(payload);
                    }
                },
                canSend: () => uiClients.TryGetValue(id, out var client) && IsOpen(client),
                onSent: (message, queueMs, sendMs) =>
                {
                    if (message.Type == "/system/initialSyncComplete" || message.Type == "/system/batchDeviceStatus")
                    {
                        this.LogDebug("Perf: {type} sent to client {clientId} after {queueMs:F1} ms in its own transmit queue ({serializeMs:F1} ms to serialize, {sendMs:F1} ms to send, {length} chars)",
                            message.Type, id, queueMs, message.SerializeMs, sendMs, message.Payload.Length);
                    }
                },
                onError: ex => this.LogError("Error sending to client {clientId}: {message}", id, ex.Message),
                onDropped: message => this.LogWarning("Dropped {type} for client {clientId}: its connection is not open",
                    message.Type ?? "message", id),
                capacity: ClientQueueCapacity,
                onOverflow: () => DisconnectLaggingClient(id))));

        private void DisconnectLaggingClient(string clientId)
        {
            this.LogWarning("Client {clientId} has {count} messages waiting and isn't keeping up; disconnecting it so it reconnects and resyncs",
                clientId, ClientQueueCapacity);

            if (uiClients.TryGetValue(clientId, out var client))
            {
                // Async: a client this far behind may not complete a close handshake promptly.
                client.Context.WebSocket.CloseAsync(CloseStatusCode.Away, "Too far behind; reconnect to resync");
            }
        }

        /// <summary>
        /// Whether a client's connection is open, without the network round trip of
        /// <c>WebSocket.IsAlive</c>.
        /// </summary>
        /// <remarks>
        /// <c>IsAlive</c> sends a ping and blocks until the pong arrives, giving up after a second. Called
        /// before every message, that adds a round trip per message (188 for a typical non-aggregated batch
        /// sync, which made it about four times slower), and while the processor is busy a late pong makes a
        /// connected client look disconnected, so its messages are dropped. Connections that die without
        /// closing are still cleaned up by websocket-sharp's once-a-minute sweep.
        /// </remarks>
        private static bool IsOpen(UiClient client) =>
            client?.Context?.WebSocket?.ReadyState == WebSocketState.Open;

        private void RemoveClientQueue(string clientId)
        {
            if (clientId != null && clientQueues.TryRemove(clientId, out var queue) && queue.IsValueCreated)
            {
                queue.Value.Dispose();
            }
        }

        /// <summary>
        /// Removes <paramref name="queue"/> only if it is still the queue registered for the client.
        /// </summary>
        private void RemoveClientQueue(string clientId, Lazy<ClientTransmitQueue> queue)
        {
            var entry = new KeyValuePair<string, Lazy<ClientTransmitQueue>>(clientId, queue);
            if (((ICollection<KeyValuePair<string, Lazy<ClientTransmitQueue>>>)clientQueues).Remove(entry) && queue.IsValueCreated)
            {
                queue.Value.Dispose();
            }
        }

        /// <summary>
        /// Sends a message to all connectd clients
        /// </summary>
        /// <param name="message"></param>
        /// <summary>
        /// SendMessageToAllClients method
        /// </summary>
        public void SendMessageToAllClients(string message)
        {
            foreach (var client in uiClients.Values)
            {
                if (!IsOpen(client))
                {
                    continue;
                }

                client.Context.WebSocket.Send(message);
            }
        }

        /// <summary>
        /// Sends a message to a specific client
        /// </summary>
        /// <param name="clientId"></param>
        /// <param name="message"></param>
        /// <summary>
        /// SendMessageToClient method
        /// </summary>
        public void SendMessageToClient(object clientId, string message)
        {
            if (clientId == null)
            {
                return;
            }

            if (uiClients.TryGetValue((string)clientId, out var client))
            {
                var socket = client.Context.WebSocket;

                if (!IsOpen(client))
                {
                    this.LogError("Unable to send message to client {id}. Client is disconnected: {message}", clientId, message);
                    return;
                }
                socket.Send(message);
            }
            else
            {
                this.LogWarning("Unable to find client with ID: {clientId}", clientId);
            }
        }
    }
}