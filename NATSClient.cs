namespace Opc.Ua.Cloud.Publisher.Configuration
{
    using Microsoft.Extensions.Logging;
    using NATS.Client.Core;
    using Newtonsoft.Json;
    using Opc.Ua.Cloud.Publisher.Interfaces;
    using Opc.Ua.Cloud.Publisher.Models;
    using System;
    using System.Collections.Generic;
    using System.Net.Security;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    public class NATSClient : IBrokerClient
    {
        // StoreForwardPublisher logs exceptions with "NotConnected" in their name without a stack trace
        private sealed class NATSNotConnectedException(string message) : InvalidOperationException(message);

        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(5);

        private NatsConnection _connection;
        private NatsConnection _altConnection;

        private readonly ILogger _logger;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ICommandProcessor _commandProcessor;
        private readonly IUAApplication _uAApplication;

        private CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

        public NATSClient(ILoggerFactory loggerFactory, ICommandProcessor commandProcessor, IUAApplication uAApplication)
        {
            _logger = loggerFactory.CreateLogger("NATSClient");
            _loggerFactory = loggerFactory;
            _commandProcessor = commandProcessor;
            _uAApplication = uAApplication;
        }

        private static bool UseAltConnectionForMetadata =>
            Settings.Instance.UseAltBrokerForMetadata && Settings.Instance.AltBrokerType == BrokerType.NATS;

        private static string GetLabel(bool isAlt) => isAlt ? "alt NATS broker" : "NATS broker";

        public async Task ConnectAsync(bool altBroker = false)
        {
            await DisconnectAsync().ConfigureAwait(false);

            await OpenConnectionAsync(altBroker).ConfigureAwait(false);

            // when the alt broker is used for metadata and is also a NATS broker, this instance owns both connections
            if (!altBroker && UseAltConnectionForMetadata)
            {
                await OpenConnectionAsync(isAlt: true).ConfigureAwait(false);
            }
        }

        public async Task DisconnectAsync()
        {
            NatsConnection connection = _connection;
            NatsConnection altConnection = _altConnection;

            // clear the fields first, so that events of the old connections are ignored from here on
            _connection = null;
            _altConnection = null;

            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();

            await CloseConnectionAsync(connection, isAlt: false).ConfigureAwait(false);
            await CloseConnectionAsync(altConnection, isAlt: true).ConfigureAwait(false);
        }

        private async Task CloseConnectionAsync(NatsConnection connection, bool isAlt)
        {
            if (connection == null)
            {
                return;
            }

            SetDiagnosticsFlag(isAlt, false);

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error while disconnecting from {Broker}: {Message}", GetLabel(isAlt), ex.Message);
            }
        }

        private async Task OpenConnectionAsync(bool isAlt)
        {
            string label = GetLabel(isAlt);
            string brokerUrl = isAlt ? Settings.Instance.AltBrokerUrl : Settings.Instance.BrokerUrl;

            if (string.IsNullOrEmpty(brokerUrl))
            {
                _logger.LogError("Broker URL not configured. Cannot connect to {Broker}!", label);
                return;
            }

            try
            {
                NatsConnection connection = new NatsConnection(BuildOptions(brokerUrl, isAlt));

                connection.ConnectionOpened += (_, _) =>
                {
                    SetConnected(connection, isAlt, true);
                    return default;
                };

                connection.ConnectionDisconnected += (_, _) =>
                {
                    SetConnected(connection, isAlt, false);
                    return default;
                };

                // e.g. missing publish or subscribe permissions, which NATS only reports asynchronously
                connection.ServerError += (_, args) =>
                {
                    _logger.LogError("{Broker} reported an error: {Error}", label, args.Error);
                    return default;
                };

                if (isAlt)
                {
                    _altConnection = connection;
                }
                else
                {
                    _connection = connection;
                }

                // Retries until it succeeds or the connection is disposed. Startup awaits us before starting the
                // telemetry engine, so only wait for a limited time and let it continue in the background.
                Task connectTask = ConnectWithRetryAsync(connection, label, _cancellationTokenSource.Token);

                if (!isAlt && !string.IsNullOrEmpty(Settings.Instance.BrokerCommandTopic))
                {
                    _ = HandleCommandsAsync(connection, connectTask, Settings.Instance.BrokerCommandTopic, _cancellationTokenSource.Token);
                }

                if (await Task.WhenAny(connectTask, Task.Delay(ConnectTimeout)).ConfigureAwait(false) == connectTask)
                {
                    await connectTask.ConfigureAwait(false);

                    SetConnected(connection, isAlt, connection.ConnectionState == NatsConnectionState.Open);
                }
                else
                {
                    // observe the exception raised if the connection gets disposed while still connecting
                    _ = connectTask.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch (Exception ex)
            {
                _logger.LogCritical("Failed to connect to {Broker}: {Message}", label, ex.Message);
            }
        }

        // The NATS library can also retry the initial connect itself, but then doesn't log why it failed,
        // e.g. because of an untrusted broker certificate.
        private async Task ConnectWithRetryAsync(NatsConnection connection, string label, CancellationToken cancellationToken)
        {
            while (true)
            {
                try
                {
                    await connection.ConnectAsync().ConfigureAwait(false);
                    return;
                }
                catch (NatsException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogError("Could not connect to {Broker}, retrying in the background: {Message}", label, ex.GetBaseException().Message);
                }

                await Task.Delay(ReconnectInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        private NatsOpts BuildOptions(string brokerUrl, bool isAlt)
        {
            Settings settings = Settings.Instance;
            BrokerSecurityOptions security = settings.GetBrokerSecurityOptions(isAlt);
            string username = isAlt ? settings.AltBrokerUsername : settings.BrokerUsername;
            string password = isAlt ? settings.AltBrokerPassword : settings.BrokerPassword;

            // the scheme is optional and allows selecting the websocket transport (ws:// or wss://)
            Uri uri = new UriBuilder(brokerUrl.Contains("://", StringComparison.Ordinal) ? brokerUrl : "nats://" + brokerUrl)
            {
                Port = (int)(isAlt ? settings.AltBrokerPort : settings.BrokerPort)
            }.Uri;

            bool useTls = security.UseTLS || security.UseCertAuth || uri.Scheme == "tls" || uri.Scheme == "wss";

            NatsAuthOpts authOpts = NatsAuthOpts.Default;
            if (!string.IsNullOrEmpty(username))
            {
                authOpts = new NatsAuthOpts { Username = username, Password = password };
            }
            else if (!string.IsNullOrEmpty(password))
            {
                authOpts = new NatsAuthOpts { Token = password };
            }

            NatsTlsOpts tlsOpts = new NatsTlsOpts { Mode = TlsMode.Disable };
            if (useTls)
            {
                tlsOpts = new NatsTlsOpts
                {
                    Mode = TlsMode.Require,
                    InsecureSkipVerify = security.AllowUntrustedCertificate,

                    // must always be set, as the websocket transport ignores all TLS options without it
                    ConfigureClientAuthentication = options =>
                    {
                        if (security.UseCertAuth)
                        {
                            options.ClientCertificateContext = SslStreamCertificateContext.Create(
                                BrokerClientCertificate.Load(_uAApplication, security.UseCustomCertAuth),
                                additionalCertificates: null,
                                offline: true);
                        }

                        return default;
                    }
                };
            }

            return new NatsOpts
            {
                Url = uri.ToString(),
                Name = settings.PublisherName ?? string.Empty,
                AuthOpts = authOpts,
                TlsOpts = tlsOpts,
                LoggerFactory = _loggerFactory,
                ConnectTimeout = ConnectTimeout,
                IgnoreAuthErrorAbort = true, // keep retrying, e.g. while credentials are being rotated on the server
                ReconnectWaitMin = ReconnectInterval,
                ReconnectWaitMax = ReconnectInterval
            };
        }

        private static bool SetDiagnosticsFlag(bool isAlt, bool connected)
        {
            bool previous;

            if (isAlt)
            {
                previous = Diagnostics.Singleton.Info.ConnectedToAltBroker;
                Diagnostics.Singleton.Info.ConnectedToAltBroker = connected;
            }
            else
            {
                previous = Diagnostics.Singleton.Info.ConnectedToBroker;
                Diagnostics.Singleton.Info.ConnectedToBroker = connected;
            }

            return previous != connected;
        }

        private void SetConnected(NatsConnection connection, bool isAlt, bool connected)
        {
            // ignore events of connections we have already replaced
            if (!ReferenceEquals(connection, isAlt ? _altConnection : _connection))
            {
                return;
            }

            if (SetDiagnosticsFlag(isAlt, connected))
            {
                if (connected)
                {
                    _logger.LogInformation("Connected to {Broker}.", GetLabel(isAlt));
                }
                else
                {
                    _logger.LogWarning("Disconnected from {Broker}, reconnecting in the background.", GetLabel(isAlt));
                }
            }
        }

        public Task PublishAsync(byte[] payload)
        {
            return PublishConfirmedAsync(_connection, isAlt: false, Settings.Instance.BrokerMessageTopic, payload, BuildHeaders());
        }

        public Task PublishMetadataAsync(byte[] payload, IReadOnlyDictionary<string, string> cloudEventAttributes = null)
        {
            bool isAlt = UseAltConnectionForMetadata;

            return PublishConfirmedAsync(isAlt ? _altConnection : _connection, isAlt, Settings.Instance.BrokerMetadataTopic, payload, BuildHeaders(cloudEventAttributes));
        }

        // Core NATS doesn't acknowledge messages, but the server processes everything sent over a connection in order.
        // A completed ping round trip on the same connection therefore confirms that the server received the message.
        // This lets store & forward detect failures, instead of the NATS library silently buffering (and possibly
        // losing) messages while disconnected.
        private async Task PublishConfirmedAsync(NatsConnection connection, bool isAlt, string subject, byte[] payload, NatsHeaders headers)
        {
            if (connection == null || connection.ConnectionState != NatsConnectionState.Open)
            {
                throw new NATSNotConnectedException($"The {GetLabel(isAlt)} is not connected.");
            }

            INatsServerInfo serverInfo = connection.ServerInfo;

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancellationTokenSource.Token);
            timeout.CancelAfter(PublishTimeout);

            try
            {
                await connection.PublishAsync(subject, payload, headers, cancellationToken: timeout.Token).ConfigureAwait(false);
                await connection.PingAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                throw new TimeoutException($"The {GetLabel(isAlt)} did not confirm the message.", ex);
            }

            // the ping only confirms the message if both used the same connection
            INatsServerInfo currentServerInfo = connection.ServerInfo;
            if (serverInfo?.Id != currentServerInfo?.Id || serverInfo?.ClientId != currentServerInfo?.ClientId)
            {
                throw new InvalidOperationException($"The connection to the {GetLabel(isAlt)} was lost while sending the message.");
            }
        }

        private static NatsHeaders BuildHeaders(IReadOnlyDictionary<string, string> cloudEventAttributes = null)
        {
            NatsHeaders headers = new NatsHeaders { ["Content-Type"] = "application/json" };

            if (cloudEventAttributes != null)
            {
                // CloudEvents binary content mode for NATS: each attribute is carried as a "ce-"-prefixed header
                foreach (KeyValuePair<string, string> attribute in cloudEventAttributes)
                {
                    headers["ce-" + attribute.Key] = PercentEncode(attribute.Value);
                }
            }

            return headers;
        }

        // header value encoding as defined by the CloudEvents NATS protocol binding
        private static string PercentEncode(string value)
        {
            StringBuilder encoded = new StringBuilder();

            foreach (byte b in Encoding.UTF8.GetBytes(value ?? string.Empty))
            {
                if (b <= 0x20 || b == '"' || b == '%' || b >= 0x7F)
                {
                    encoded.Append('%').Append(b.ToString("X2"));
                }
                else
                {
                    encoded.Append((char)b);
                }
            }

            return encoded.ToString();
        }

        // handles all incoming commands from the cloud
        private async Task HandleCommandsAsync(NatsConnection connection, Task connectTask, string commandTopic, CancellationToken cancellationToken)
        {
            try
            {
                await connectTask.WaitAsync(cancellationToken).ConfigureAwait(false);

                // the NATS library automatically re-subscribes after a reconnect
                await foreach (NatsMsg<byte[]> message in connection.SubscribeAsync<byte[]>(commandTopic, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    // the command topic may contain wildcards that also match our own responses
                    if (message.Subject != Settings.Instance.BrokerResponseTopic)
                    {
                        await HandleCommandAsync(connection, message).ConfigureAwait(false);
                    }
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogError("The subscription to command topic {Topic} was ended by the NATS broker.", commandTopic);
                }
            }
            catch (Exception ex)
            {
                // a failed initial connect is already logged by the caller
                if (!cancellationToken.IsCancellationRequested && !connectTask.IsFaulted)
                {
                    _logger.LogError(ex, "Receiving commands from topic {Topic} failed.", commandTopic);
                }
            }
        }

        private async Task HandleCommandAsync(NatsConnection connection, NatsMsg<byte[]> message)
        {
            ResponseModel response = new()
            {
                TimeStamp = DateTime.UtcNow,
            };

            try
            {
                string requestPayload = Encoding.UTF8.GetString(message.Data ?? []);
                _logger.LogInformation("Received command with topic: {Topic} and payload: {Payload}", message.Subject, requestPayload);

                RequestModel request = JsonConvert.DeserializeObject<RequestModel>(requestPayload)
                    ?? throw new ArgumentException("The command payload is empty.");

                // discard messages that are older than 15 seconds
                if (request.TimeStamp < DateTime.UtcNow.AddSeconds(-15))
                {
                    _logger.LogInformation("Discarding old message with timestamp {TimeStamp}", request.TimeStamp);
                    return;
                }

                response.CorrelationId = request.CorrelationId;

                byte[] result = request.Command switch
                {
                    "publishnodes" => await _commandProcessor.PublishNodesAsync(requestPayload).ConfigureAwait(false),
                    "unpublishnodes" => await _commandProcessor.UnpublishNodesAsync(requestPayload).ConfigureAwait(false),
                    "unpublishallnodes" => await _commandProcessor.UnpublishAllNodesAsync().ConfigureAwait(false),
                    "getpublishednodes" => _commandProcessor.GetPublishedNodes(),
                    "getinfo" => _commandProcessor.GetInfo(),
                    _ => throw new NotSupportedException("Unknown command " + request.Command)
                };

                response.Status = Encoding.UTF8.GetString(result);
                response.Success = true;

                await PublishResponseAsync(connection, message, response).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handling the command failed.");
                response.Status = ex.Message;
                response.Success = false;

                try
                {
                    await PublishResponseAsync(connection, message, response).ConfigureAwait(false);
                }
                catch (Exception publishEx)
                {
                    _logger.LogError(publishEx, "Failed to publish error response");
                }
            }
        }

        // supports the NATS request/reply pattern and falls back to the configured response topic for plain messages
        private async Task PublishResponseAsync(NatsConnection connection, NatsMsg<byte[]> message, ResponseModel response)
        {
            string responseTopic = string.IsNullOrEmpty(message.ReplyTo) ? Settings.Instance.BrokerResponseTopic : message.ReplyTo;
            if (string.IsNullOrEmpty(responseTopic))
            {
                _logger.LogWarning("No response sent, as neither a reply subject nor a broker response topic was specified.");
                return;
            }

            byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(response));

            await PublishConfirmedAsync(connection, isAlt: false, responseTopic, payload, BuildHeaders()).ConfigureAwait(false);
        }
    }
}
