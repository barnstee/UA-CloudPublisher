namespace Opc.Ua.Cloud.Publisher.Configuration
{
    using Microsoft.Extensions.Logging;
    using MQTTnet;
    using MQTTnet.Exceptions;
    using MQTTnet.Packets;
    using MQTTnet.Protocol;
    using Newtonsoft.Json;
    using Opc.Ua.Cloud.Publisher.Interfaces;
    using Opc.Ua.Cloud.Publisher.Models;
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net.Security;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Web;

    public class MQTTClient : IBrokerClient
    {
        private IMqttClient _client = null;
        private IMqttClient _altClient = null;
        private bool _isAltBroker = false;

        // Guards against concurrent reconnect loops. MQTTnet raises DisconnectedAsync for EVERY
        // failed ConnectAsync attempt, not only for a connection that was previously established.
        // Since the reconnect loop itself calls ConnectAsync, each failure re-entered the handler
        // and started an additional loop, which then produced its own failures: the loops
        // multiplied until dozens of them were calling ConnectAsync on the same client instance
        // within the same second. MQTTnet rejects the overlapping calls with
        // "Not allowed to connect while connect/disconnect is pending", so the client could never
        // recover and the publisher stayed permanently offline. Only one loop may run per client.
        private int _reconnecting;
        private int _altReconnecting;

        private readonly ILogger _logger;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ICommandProcessor _commandProcessor;
        private readonly IUAApplication _uAApplication;

        private readonly object _decoderLock = new object();

        private CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

        public MQTTClient(ILoggerFactory loggerFactory, ICommandProcessor commandProcessor, IUAApplication uAApplication)
        {
            _logger = loggerFactory.CreateLogger("MQTTClient");
            _loggerFactory = loggerFactory;
            _commandProcessor = commandProcessor;
            _uAApplication = uAApplication;
        }

        public class MqttClientCertificatesProvider : IMqttClientCertificatesProvider
        {
            private readonly IUAApplication _uAApplication;
            private readonly bool _useCustomCert;

            public MqttClientCertificatesProvider(IUAApplication uAApplication, bool useCustomCert)
            {
                _uAApplication = uAApplication;
                _useCustomCert = useCustomCert;
            }

            X509CertificateCollection IMqttClientCertificatesProvider.GetCertificates()
            {
                return new X509CertificateCollection() { BrokerClientCertificate.Load(_uAApplication, _useCustomCert) };
            }
        }

        public async Task DisconnectAsync()
        {
            IMqttClient client = _client;
            IMqttClient altClient = _altClient;

            // clear the fields first, so that the disconnect handlers of the old clients don't try to reconnect
            _client = null;
            _altClient = null;

            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();

            if (client != null)
            {
                await CloseClientAsync(client).ConfigureAwait(false);
                SetConnected(false);
            }

            // tear down any existing alt metadata client (owned by the primary instance)
            if (altClient != null)
            {
                await CloseClientAsync(altClient).ConfigureAwait(false);
                Diagnostics.Singleton.Info.ConnectedToAltBroker = false;
            }
        }

        private async Task CloseClientAsync(IMqttClient client)
        {
            try
            {
                if (client.IsConnected)
                {
                    await client.DisconnectAsync().ConfigureAwait(false);
                }

                client.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Error while disconnecting from MQTT broker: {ex.Message}");
            }
        }

        public async Task ConnectAsync(bool altBroker = false)
        {
            // disconnect if still connected
            await DisconnectAsync().ConfigureAwait(false);

            _isAltBroker = altBroker;

            await ConnectClientAsync(altBroker).ConfigureAwait(false);

            // when the alt broker is used for metadata and is the same kind (MQTT) as the primary broker,
            // connect a dedicated client to it here, even if the primary broker isn't reachable (yet)
            if (!altBroker && Settings.Instance.UseAltBrokerForMetadata && Settings.Instance.AltBrokerType == BrokerType.MQTT)
            {
                try
                {
                    await ConnectAltMetadataClientAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogCritical("Failed to connect to alt MQTT broker: " + ex.Message);
                }
            }
        }

        private async Task ConnectClientAsync(bool altBroker)
        {
            try
            {
                // read our settings
                string brokerUrl = altBroker ? Settings.Instance.AltBrokerUrl : Settings.Instance.BrokerUrl;
                uint brokerPort = altBroker ? Settings.Instance.AltBrokerPort : Settings.Instance.BrokerPort;
                string username = altBroker ? Settings.Instance.AltBrokerUsername : Settings.Instance.BrokerUsername;
                string password = altBroker ? Settings.Instance.AltBrokerPassword : Settings.Instance.BrokerPassword;
                string receiveTopic = altBroker ? Settings.Instance.BrokerDataReceivedTopic : Settings.Instance.BrokerCommandTopic;

                if (string.IsNullOrEmpty(brokerUrl))
                {
                    // no broker URL configured = nothing to connect to!
                    _logger.LogError("Broker URL not configured. Cannot connect to broker!");
                    return;
                }

                // create MQTT client
                _client = new MqttClientFactory().CreateMqttClient();
                _client.ApplicationMessageReceivedAsync += msg => HandleMessageAsync(msg);

                MqttClientOptionsBuilder clientOptions = BuildClientOptions(altBroker, brokerUrl, brokerPort, username, password);

                // capture this specific client + cancellation token so the reconnect loop below only ever
                // manages this connection attempt and stops once the client is replaced or shut down
                IMqttClient thisClient = _client;
                CancellationToken thisToken = _cancellationTokenSource.Token;

                // setup disconnection handling with automatic reconnect-until-successful
                _client.DisconnectedAsync += async disconnectArgs =>
                {
                    // ignore disconnects from a client instance we have already replaced
                    if (!ReferenceEquals(_client, thisClient))
                    {
                        return;
                    }

                    _logger.LogWarning($"Disconnected from MQTT broker: {disconnectArgs.Reason}");

                    await ReconnectLoopAsync(thisClient, clientOptions, receiveTopic, thisToken, () => ReferenceEquals(_client, thisClient), SetConnected, "MQTT broker").ConfigureAwait(false);
                };

                try
                {
                    MqttClientConnectResult connectResult = await _client.ConnectAsync(clientOptions.Build(), _cancellationTokenSource.Token).ConfigureAwait(false);

                    if (connectResult.ResultCode != MqttClientConnectResultCode.Success)
                    {
                        string status = GetStatus(connectResult.UserProperties)?.ToString("x4");
                        throw new Exception($"Connection to MQTT broker failed. Status: {connectResult.ResultCode}; status: {status}");
                    }

                    await SubscribeReceiveTopicAsync(_client, receiveTopic).ConfigureAwait(false);

                    if (altBroker)
                    {
                        Diagnostics.Singleton.Info.ConnectedToAltBroker = true;
                    }
                    else
                    {
                        Diagnostics.Singleton.Info.ConnectedToBroker = true;
                    }

                    _logger.LogInformation("Connected to MQTT broker.");
                }
                catch (MqttCommunicationException ex)
                {
                    _logger.LogCritical($"Failed to connect with reason {ex.HResult} and message: {ex.GetBaseException().Message}");
                    if ((ex.Data != null) && (ex.Data.Count > 0))
                    {
                        foreach (var prop in ex.Data)
                        {
                            _logger.LogCritical($"{prop.ToString()}");
                        }
                    }

                    // The INITIAL connect failed. Start a retry loop so the publisher does not stay
                    // up but permanently offline whenever the broker is not yet listening (e.g. both
                    // come up together after a host reboot).
                    //
                    // NOTE: MQTTnet 5 DOES raise DisconnectedAsync for a failed connect attempt, so
                    // the handler above may also try to start a loop. ReconnectLoopAsync guards
                    // against that with _reconnecting: whichever call gets there first wins and the
                    // rest return immediately. Without that guard the loops multiply, because every
                    // ConnectAsync failure inside a loop raises DisconnectedAsync again.
                    //
                    // This MUST NOT be awaited: ReconnectLoopAsync loops until it connects, and
                    // ConnectAsync is awaited from Startup, so awaiting here would block startup
                    // before the telemetry engine and the persistency file are loaded - stopping
                    // ALL publishing, not just recovering the connection.
                    _ = Task.Run(async () =>
                        await ReconnectLoopAsync(thisClient, clientOptions, receiveTopic, thisToken, () => ReferenceEquals(_client, thisClient), SetConnected, "MQTT broker").ConfigureAwait(false));
                }
            }
            catch (Exception ex)
            {
                _logger.LogCritical("Failed to connect to MQTT broker: " + ex.Message);
            }
        }

        // Updates the broker-connected diagnostics flag for this instance (primary broker vs. a separate alt instance).
        private void SetConnected(bool connected)
        {
            if (_isAltBroker)
            {
                Diagnostics.Singleton.Info.ConnectedToAltBroker = connected;
            }
            else
            {
                Diagnostics.Singleton.Info.ConnectedToBroker = connected;
            }
        }

        // Subscribes the given client to its receive topic (command topic for the primary broker, data-received
        // topic for a separate alt instance). No-op when no receive topic is configured.
        private async Task SubscribeReceiveTopicAsync(IMqttClient client, string receiveTopic)
        {
            if (string.IsNullOrEmpty(receiveTopic))
            {
                return;
            }

            MqttClientSubscribeResult subscribeResult = await client.SubscribeAsync(
                new MqttTopicFilter
                {
                    Topic = receiveTopic,
                    QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce
                }).ConfigureAwait(false);

            // make sure subscriptions were successful
            if (subscribeResult.Items.Count != 1 || subscribeResult.Items.ElementAt(0).ResultCode != MqttClientSubscribeResultCode.GrantedQoS0)
            {
                throw new ApplicationException("Failed to subscribe");
            }
        }

        // Keeps trying to reconnect the given client until it succeeds, the token is cancelled, or the client is
        // replaced by a newer connection attempt (isCurrent returns false). On a successful reconnect it re-subscribes
        // (clean sessions drop subscriptions on disconnect) and restores the connected diagnostics flag.
        private async Task ReconnectLoopAsync(IMqttClient client, MqttClientOptionsBuilder options, string receiveTopic, CancellationToken token, Func<bool> isCurrent, Action<bool> setConnected, string label)
        {
            // Only ever run one reconnect loop per client (see _reconnecting). Entering this method
            // again while a loop is already running would add a second caller of ConnectAsync on the
            // same client, which MQTTnet rejects outright. A 'ref' local cannot survive an await, so
            // the two gates are selected explicitly instead.
            bool isAltClient = ReferenceEquals(client, _altClient);

            if (isAltClient)
            {
                if (Interlocked.CompareExchange(ref _altReconnecting, 1, 0) != 0)
                {
                    return;
                }
            }
            else
            {
                if (Interlocked.CompareExchange(ref _reconnecting, 1, 0) != 0)
                {
                    return;
                }
            }

            try
            {
                // we just lost the connection, so reflect that immediately
                setConnected(false);

                while (!token.IsCancellationRequested && isCurrent() && !client.IsConnected)
                {
                    try
                    {
                        // wait before (re)trying so we don't hammer the broker
                        await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);

                        MqttClientConnectResult connectResult = await client.ConnectAsync(options.Build(), token).ConfigureAwait(false);

                        if (connectResult.ResultCode == MqttClientConnectResultCode.Success)
                        {
                            // a clean session drops server-side subscriptions, so re-subscribe after reconnecting
                            await SubscribeReceiveTopicAsync(client, receiveTopic).ConfigureAwait(false);

                            _logger.LogInformation($"Reconnected to {label}.");
                            break;
                        }

                        string status = GetStatus(connectResult.UserProperties)?.ToString("x4");
                        _logger.LogWarning($"Reconnect to {label} failed. Status: {connectResult.ResultCode}; status: {status}. Retrying in 5 seconds...");
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Reconnect to {label} failed: {ex.GetBaseException().Message}. Retrying in 5 seconds...");
                    }
                }

                // restore the flag only if this client is still the active one and actually connected
                if (isCurrent() && client.IsConnected)
                {
                    setConnected(true);
                }
            }
            finally
            {
                if (isAltClient)
                {
                    Interlocked.Exchange(ref _altReconnecting, 0);
                }
                else
                {
                    Interlocked.Exchange(ref _reconnecting, 0);
                }
            }
        }

        // Builds the TLS options for a broker connection. Note that setting AllowUntrustedCertificates and
        // IgnoreCertificateChainErrors alone is not enough in MQTTnet: its default validation callback still
        // rejects certificates (e.g. on hostname mismatch or an untrusted root), which surfaces as
        // "The remote certificate was rejected by the provided RemoteCertificateValidationCallback".
        // We therefore install an explicit validation handler when the user opted in to untrusted certificates.
        private static MqttClientTlsOptions BuildTlsOptions(bool useTls, bool allowUntrusted, IMqttClientCertificatesProvider certificatesProvider = null)
        {
            MqttClientTlsOptions tlsOptions = new MqttClientTlsOptions
            {
                UseTls = useTls,
                AllowUntrustedCertificates = allowUntrusted,
                IgnoreCertificateChainErrors = allowUntrusted
            };

            if (certificatesProvider != null)
            {
                tlsOptions.ClientCertificatesProvider = certificatesProvider;
            }

            // MQTTnet checks for revoked certificates and by default also rejects those whose revocation status can't
            // be determined, e.g. as private CAs usually don't publish a revocation list
            tlsOptions.CertificateValidationHandler = allowUntrusted ? _ => true : IsTrustedCertificate;

            return tlsOptions;
        }

        private static bool IsTrustedCertificate(MqttClientCertificateValidationEventArgs args)
        {
            if (args.SslPolicyErrors == SslPolicyErrors.None)
            {
                return true;
            }

            return args.SslPolicyErrors == SslPolicyErrors.RemoteCertificateChainErrors
                && args.Chain.ChainStatus.Length > 0
                && args.Chain.ChainStatus.All(status => status.Status is X509ChainStatusFlags.RevocationStatusUnknown or X509ChainStatusFlags.OfflineRevocation);
        }

        // Builds the MQTT client options for the given broker, applying the same SAS-token, TLS, WebSocket and
        // certificate logic used for the primary broker so the alt broker connection behaves identically.
        // clientIdSuffix must be non-empty for any additional (e.g. alt broker) connection: MQTT requires a unique
        // client ID per connection, otherwise the broker disconnects the previously connected client (seen as a
        // "NormalDisconnection" flapping loop between the primary and alt connections).
        private MqttClientOptionsBuilder BuildClientOptions(bool isAlt, string brokerUrl, uint brokerPort, string username, string password, string clientIdSuffix = "")
        {
            BrokerSecurityOptions security = Settings.Instance.GetBrokerSecurityOptions(isAlt);
            string publisherName = Settings.Instance.PublisherName;
            string clientId = publisherName + clientIdSuffix;

            // create MQTT password
            if (security.CreateSASToken)
            {
                // create SAS token as password
                TimeSpan sinceEpoch = DateTime.UtcNow - new DateTime(1970, 1, 1);
                int week = 60 * 60 * 24 * 7;
                string expiry = Convert.ToString((int)sinceEpoch.TotalSeconds + week);
                string stringToSign = HttpUtility.UrlEncode(brokerUrl + "/devices/" + publisherName) + "\n" + expiry;
                using HMACSHA256 hmac = new HMACSHA256(Convert.FromBase64String(password));
                string signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
                password = "SharedAccessSignature sr=" + HttpUtility.UrlEncode(brokerUrl + "/devices/" + publisherName) + "&sig=" + HttpUtility.UrlEncode(signature) + "&se=" + expiry;
            }

            MqttClientOptionsBuilder clientOptions = new MqttClientOptionsBuilder()
                    .WithClientId(clientId)
                    .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
                    .WithTimeout(TimeSpan.FromSeconds(10))
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(100))
                    .WithCleanSession(true); // clear existing subscriptions

            // port 443 selects the websocket transport, which requires a ws:// or wss:// URL
            bool useWebSocket = (brokerPort == 443) && brokerUrl.StartsWith("ws", StringComparison.OrdinalIgnoreCase) && brokerUrl.Contains("://", StringComparison.Ordinal);

            clientOptions = useWebSocket
                ? clientOptions.WithWebSocketServer(o => o.WithUri(brokerUrl))
                : clientOptions.WithTcpServer(brokerUrl, (int?)brokerPort);

            if (security.UseCertAuth)
            {
                return clientOptions
                    .WithTlsOptions(BuildTlsOptions(true, security.AllowUntrustedCertificate, new MqttClientCertificatesProvider(_uAApplication, security.UseCustomCertAuth)))
                    .WithCredentials(publisherName, string.Empty);
            }

            return clientOptions
                .WithTlsOptions(BuildTlsOptions(security.UseTLS, security.AllowUntrustedCertificate))
                .WithCredentials(username, password);
        }

        // Connects a dedicated client to the alt broker for publishing metadata. This mirrors the Kafka client's
        // alt producer: the primary instance owns a second connection used only for metadata when the alt broker
        // is configured for metadata and is the same kind (MQTT) as the primary broker.
        private async Task ConnectAltMetadataClientAsync()
        {
            string brokerUrl = Settings.Instance.AltBrokerUrl;
            uint brokerPort = Settings.Instance.AltBrokerPort;
            string username = Settings.Instance.AltBrokerUsername;
            string password = Settings.Instance.AltBrokerPassword;

            if (string.IsNullOrEmpty(brokerUrl))
            {
                _logger.LogError("Alt broker URL not configured. Cannot connect to alt broker!");
                return;
            }

            MqttClientOptionsBuilder altClientOptions = BuildClientOptions(isAlt: true, brokerUrl, brokerPort, username, password, "-alt");

            _altClient = new MqttClientFactory().CreateMqttClient();

            // capture this specific client + cancellation token so the reconnect loop below only ever
            // manages this connection attempt and stops once the client is replaced or shut down
            IMqttClient thisAltClient = _altClient;
            CancellationToken thisAltToken = _cancellationTokenSource.Token;

            // setup disconnection handling with automatic reconnect-until-successful
            _altClient.DisconnectedAsync += async disconnectArgs =>
            {
                // ignore disconnects from a client instance we have already replaced
                if (!ReferenceEquals(_altClient, thisAltClient))
                {
                    return;
                }

                _logger.LogWarning($"Disconnected from alt MQTT broker: {disconnectArgs.Reason}");

                await ReconnectLoopAsync(thisAltClient, altClientOptions, null, thisAltToken, () => ReferenceEquals(_altClient, thisAltClient), connected => Diagnostics.Singleton.Info.ConnectedToAltBroker = connected, "alt MQTT broker").ConfigureAwait(false);
            };

            try
            {
                MqttClientConnectResult connectResult = await _altClient.ConnectAsync(altClientOptions.Build(), _cancellationTokenSource.Token).ConfigureAwait(false);

                if (connectResult.ResultCode != MqttClientConnectResultCode.Success)
                {
                    string status = GetStatus(connectResult.UserProperties)?.ToString("x4");
                    throw new Exception($"Connection to alt MQTT broker failed. Status: {connectResult.ResultCode}; status: {status}");
                }

                Diagnostics.Singleton.Info.ConnectedToAltBroker = true;

                _logger.LogInformation("Connected to alt MQTT broker.");
            }
            catch (Exception ex)
            {
                _logger.LogCritical("Failed to connect to alt MQTT broker: " + ex.GetBaseException().Message);

                Diagnostics.Singleton.Info.ConnectedToAltBroker = false;

                // The INITIAL connect failed, so MQTTnet will never raise DisconnectedAsync for this
                // client - that event only fires for a connection that was established at least once.
                // Keep the client (rather than disposing it) and drive the same reconnect loop the
                // disconnect handler uses, so a broker that is merely slow to start does not leave
                // metadata publishing permanently broken.
                //
                // PublishMetadataAsync throws while _altClient is null, and would keep throwing
                // forever if we nulled it here; retaining the instance lets it start working as soon
                // as the broker accepts the connection.
                //
                // Not awaited, for the same reason as the primary client above: this method is
                // called from ConnectAsync, which Startup awaits before starting the telemetry
                // engine.
                _ = Task.Run(async () =>
                    await ReconnectLoopAsync(thisAltClient, altClientOptions, null, thisAltToken, () => ReferenceEquals(_altClient, thisAltClient), connected => Diagnostics.Singleton.Info.ConnectedToAltBroker = connected, "alt MQTT broker").ConfigureAwait(false));
            }
        }

        public async Task PublishAsync(byte[] payload)
        {
            if (_client == null)
            {
                throw new InvalidOperationException("MQTT client is not connected.");
            }

            MqttApplicationMessage message = new MqttApplicationMessageBuilder()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithTopic(Settings.Instance.BrokerMessageTopic)
                .WithPayload(payload)
                .Build();

            await _client.PublishAsync(message, _cancellationTokenSource.Token).ConfigureAwait(false);
        }

        public async Task PublishMetadataAsync(byte[] payload, IReadOnlyDictionary<string, string> cloudEventAttributes = null)
        {
            // when the alt broker is used for metadata and is the same kind (MQTT) as the primary broker, the
            // primary instance routes metadata to its dedicated alt client (mirrors the Kafka client). A separate
            // alt-broker instance (_isAltBroker) always publishes via its own _client.
            if (!_isAltBroker && Settings.Instance.UseAltBrokerForMetadata && Settings.Instance.AltBrokerType == BrokerType.MQTT)
            {
                if (_altClient == null)
                {
                    throw new InvalidOperationException("Alternate MQTT client is not connected.");
                }

                // The alt client is retained across a failed initial connect while its reconnect
                // loop retries in the background, so it can exist without being connected yet.
                if (!_altClient.IsConnected)
                {
                    throw new InvalidOperationException("Alternate MQTT client is not connected yet; reconnect in progress.");
                }

                await _altClient.PublishAsync(BuildMetadataMessage(payload, cloudEventAttributes), _cancellationTokenSource.Token).ConfigureAwait(false);

                return;
            }

            if (_client == null)
            {
                throw new InvalidOperationException("MQTT client is not connected.");
            }

            await _client.PublishAsync(BuildMetadataMessage(payload, cloudEventAttributes), _cancellationTokenSource.Token).ConfigureAwait(false);
        }

        // Builds the metadata MQTT message. When CloudEvents attributes are supplied (CloudEvents binary content mode)
        // they are added as MQTT user properties and the content type is taken from the 'datacontenttype' attribute.
        private MqttApplicationMessage BuildMetadataMessage(byte[] payload, IReadOnlyDictionary<string, string> cloudEventAttributes)
        {
            MqttApplicationMessageBuilder builder = new MqttApplicationMessageBuilder()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithTopic(Settings.Instance.BrokerMetadataTopic)
                .WithPayload(payload);

            if (cloudEventAttributes != null)
            {
                foreach (KeyValuePair<string, string> attribute in cloudEventAttributes)
                {
                    builder = builder.WithUserProperty(attribute.Key, Encoding.UTF8.GetBytes(attribute.Value));
                }

                if (cloudEventAttributes.TryGetValue("datacontenttype", out string contentType))
                {
                    builder = builder.WithContentType(contentType);
                }
            }

            return builder.Build();
        }

        private MqttApplicationMessage BuildResponse(string status, string id, byte[] payload)
        {
            string responseTopic = Settings.Instance.BrokerResponseTopic;

            return new MqttApplicationMessageBuilder()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithTopic($"{responseTopic}/{status}/{id}")
                .WithPayload(payload)
                .Build();
        }

        // Matches the topics created by BuildResponse(). Only the known status codes are checked, as the command
        // topics may be located below the response topic.
        private static bool IsResponseTopic(string topic)
        {
            string responseTopic = Settings.Instance.BrokerResponseTopic;

            return topic.StartsWith($"{responseTopic}/200/", StringComparison.Ordinal)
                || topic.StartsWith($"{responseTopic}/500/", StringComparison.Ordinal);
        }

        // parses status from packet properties
        private int? GetStatus(List<MqttUserProperty> properties)
        {
            if (properties == null)
            {
                return null;
            }

            MqttUserProperty status = properties.FirstOrDefault(up => up.Name == "status");
            if (status == null)
            {
                return null;
            }

            return int.Parse(status.ReadValueAsString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        // handles all incoming messages
        private async Task HandleMessageAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            // the command topic may contain wildcards that also match responses, answering those would never end
            if (IsResponseTopic(args.ApplicationMessage.Topic))
            {
                return;
            }

            string requestID = string.Empty;

            ResponseModel response = new()
            {
                TimeStamp = DateTime.UtcNow,
            };

            try
            {
                _logger.LogInformation($"Received cloud command with topic: {args.ApplicationMessage.Topic} and payload: {args.ApplicationMessage.ConvertPayloadToString()}");

                string requestTopic = Settings.Instance.BrokerCommandTopic;
                int queryStart = args.ApplicationMessage.Topic.IndexOf('?');
                if (queryStart >= 0 && queryStart < args.ApplicationMessage.Topic.Length - 1)
                {
                    // skip the leading '?' so the ID is usable on its own
                    requestID = args.ApplicationMessage.Topic.Substring(queryStart + 1);
                }

                string requestPayload = args.ApplicationMessage.ConvertPayloadToString();

                // parse the message
                RequestModel request = JsonConvert.DeserializeObject<RequestModel>(requestPayload);

                // discard messages that are older than 15 seconds
                if (request.TimeStamp < DateTime.UtcNow.AddSeconds(-15))
                {
                    _logger.LogInformation($"Discarding old message with timestamp {request.TimeStamp}");
                    return;
                }

                response.CorrelationId = request.CorrelationId;
                // route this to the right handler
                if (args.ApplicationMessage.Topic.StartsWith(requestTopic.TrimEnd('#') + "PublishNodes"))
                {
                    response.Status = Encoding.UTF8.GetString(await _commandProcessor.PublishNodesAsync(requestPayload).ConfigureAwait(false));
                    response.Success = true;
                }
                else if (args.ApplicationMessage.Topic.StartsWith(requestTopic.TrimEnd('#') + "UnpublishNodes"))
                {
                    response.Status = Encoding.UTF8.GetString(await _commandProcessor.UnpublishNodesAsync(requestPayload).ConfigureAwait(false));
                    response.Success = true;
                }
                else if (args.ApplicationMessage.Topic.StartsWith(requestTopic.TrimEnd('#') + "UnpublishAllNodes"))
                {
                    response.Status = Encoding.UTF8.GetString(await _commandProcessor.UnpublishAllNodesAsync().ConfigureAwait(false));
                    response.Success = true;
                }
                else if (args.ApplicationMessage.Topic.StartsWith(requestTopic.TrimEnd('#') + "GetPublishedNodes"))
                {
                    response.Status = Encoding.UTF8.GetString(_commandProcessor.GetPublishedNodes());
                    response.Success = true;
                }
                else if (args.ApplicationMessage.Topic.StartsWith(requestTopic.TrimEnd('#') + "GetInfo"))
                {
                    response.Status = Encoding.UTF8.GetString(_commandProcessor.GetInfo());
                    response.Success = true;
                }
                else
                {
                    _logger.LogError("Unknown command received: " + args.ApplicationMessage.Topic);
                    response.Status = "Unknown command " + args.ApplicationMessage.Topic;
                    response.Success = false;
                }

                // send response to MQTT broker
                await _client.PublishAsync(BuildResponse("200", requestID, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(response))), _cancellationTokenSource.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HandleMessageAsync");
                response.Status = ex.Message;
                response.Success = false;

                // send error to MQTT broker
                try
                {
                    if (_client != null)
                    {
                        await _client.PublishAsync(BuildResponse("500", requestID, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(response))), _cancellationTokenSource.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception publishEx)
                {
                    _logger.LogError(publishEx, "Failed to publish error response");
                }
            }
        }
    }
}