using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Opc.Ua.Cloud.Publisher;
using Opc.Ua.Cloud.Publisher.Interfaces;
using Opc.Ua.Cloud.Publisher.Models;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public class KafkaClient : IBrokerClient
{
    private IProducer<Null, string> _producer = null;
    private IProducer<Null, string> _altProducer = null;
    private IConsumer<Ignore, byte[]> _consumer = null;

    private readonly ILogger _logger;
    private readonly ICommandProcessor _commandProcessor;

    private CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

    // Periodic liveness probe: catches "broker came back" while we are idle.
    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConnectRetryInterval = TimeSpan.FromSeconds(5);
    private Timer _healthCheckTimer;
    private int _healthCheckInFlight;

    // Guards activating a producer in the background against a concurrent disconnect.
    private readonly object _connectionLock = new object();

    public KafkaClient(ILoggerFactory loggerFactory, ICommandProcessor commandProcessor)
    {
        _logger = loggerFactory.CreateLogger("KafkaClient");
        _commandProcessor = commandProcessor;
    }

    // Updates the diagnostics flag for the given broker (primary vs alt) and logs transitions.
    private void SetBrokerConnected(IProducer<Null, string> producer, bool isAlt, bool connected, string reason)
    {
        // ignore producers that are not in use (yet or anymore), another broker may own the flag by now
        if (!ReferenceEquals(producer, isAlt ? _altProducer : _producer))
        {
            return;
        }

        bool previous = isAlt
            ? Diagnostics.Singleton.Info.ConnectedToAltBroker
            : Diagnostics.Singleton.Info.ConnectedToBroker;

        if (isAlt)
        {
            Diagnostics.Singleton.Info.ConnectedToAltBroker = connected;
        }
        else
        {
            Diagnostics.Singleton.Info.ConnectedToBroker = connected;
        }

        if (previous != connected)
        {
            string label = isAlt ? "alt Kafka broker" : "Kafka broker";
            if (connected)
            {
                _logger.LogInformation($"Connection to {label} established ({reason}).");
            }
            else
            {
                _logger.LogWarning($"Connection to {label} lost ({reason}).");
            }
        }
    }

    // Builds the librdkafka asynchronous error handler. This fires on broker-down,
    // all-brokers-down, transport errors and fatal errors, even when we are not
    // actively producing - giving us a live signal to flip the diagnostics flag.
    private Action<IProducer<Null, string>, Error> BuildProducerErrorHandler(bool isAlt)
    {
        return (producer, error) =>
        {
            if (error == null)
            {
                return;
            }

            // Treat fatal errors and known disconnect codes as "not connected".
            bool isDisconnect =
                error.IsFatal
                || error.Code == ErrorCode.Local_AllBrokersDown
                || error.Code == ErrorCode.Local_Transport
                || error.Code == ErrorCode.Local_Authentication
                || error.Code == ErrorCode.BrokerNotAvailable
                || error.Code == ErrorCode.NetworkException;

            if (isDisconnect)
            {
                SetBrokerConnected(producer, isAlt, false, $"{error.Code}: {error.Reason}");
            }
            else
            {
                _logger.LogWarning($"Kafka producer error ({(isAlt ? "alt" : "primary")}): {error.Code} - {error.Reason}");
            }
        };
    }

    // Wraps ProduceAsync so we can flip the diagnostics flag on each outcome:
    // success -> connected = true (recovery), ProduceException -> connected = false (e.g. Local_MsgTimedOut).
    private async Task TryPublishAsync(IProducer<Null, string> producer, string topic, Message<Null, string> message, bool isAlt)
    {
        try
        {
            await producer.ProduceAsync(topic, message, _cancellationTokenSource.Token).ConfigureAwait(false);

            SetBrokerConnected(producer, isAlt, true, "publish succeeded");
        }
        catch (ProduceException<Null, string> ex)
        {
            SetBrokerConnected(producer, isAlt, false, $"publish failed: {ex.Error.Code} - {ex.Error.Reason}");

            throw;
        }
    }

    // Lazily starts a background timer that periodically probes each producer with GetMetadata.
    // This catches the "broker came back" case while we are idle (no publishes in flight).
    private void EnsureHealthCheckTimerStarted()
    {
        if (_healthCheckTimer != null)
        {
            return;
        }

        _healthCheckTimer = new Timer(
            HealthCheckCallback,
            state: null,
            dueTime: HealthCheckInterval,
            period: HealthCheckInterval);
    }

    private void HealthCheckCallback(object _)
    {
        // Prevent overlapping probes if a previous one is still running.
        if (Interlocked.Exchange(ref _healthCheckInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            ProbeProducerHealth(_producer, isAlt: false);
            ProbeProducerHealth(_altProducer, isAlt: true);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Kafka health check failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _healthCheckInFlight, 0);
        }
    }

    private void ProbeProducerHealth(IProducer<Null, string> producer, bool isAlt)
    {
        if (producer == null)
        {
            return;
        }

        try
        {
            using var adminClient = new DependentAdminClientBuilder(producer.Handle).Build();
            Metadata metadata = adminClient.GetMetadata(HealthCheckTimeout);

            bool healthy = metadata?.Brokers != null && metadata.Brokers.Count > 0;

            SetBrokerConnected(producer, isAlt, healthy, healthy ? "health check ok" : "health check returned no brokers");
        }
        catch (KafkaException ex)
        {
            SetBrokerConnected(producer, isAlt, false, $"health check failed: {ex.Error.Code} - {ex.Error.Reason}");
        }
        catch (Exception ex)
        {
            SetBrokerConnected(producer, isAlt, false, $"health check failed: {ex.Message}");
        }
    }

    // Verifies the broker is actually reachable by requesting cluster metadata.
    // ProducerBuilder.Build() does not open a connection (it connects lazily on first use),
    // so we piggy-back a dependent AdminClient on the producer's handle and call GetMetadata
    // with a bounded timeout. Returns true if at least one broker responded, otherwise false.
    private bool VerifyBrokerConnection(IProducer<Null, string> producer, string brokerLabel)
    {
        if (producer == null)
        {
            return false;
        }

        try
        {
            using var adminClient = new DependentAdminClientBuilder(producer.Handle).Build();
            Metadata metadata = adminClient.GetMetadata(TimeSpan.FromSeconds(10));

            if (metadata?.Brokers == null || metadata.Brokers.Count == 0)
            {
                _logger.LogError($"No brokers returned in metadata from {brokerLabel}.");
                return false;
            }

            _logger.LogInformation($"Verified connection to {brokerLabel}: {metadata.Brokers.Count} broker(s) reachable.");
            return true;
        }
        catch (KafkaException ex)
        {
            _logger.LogError($"Failed to verify connection to {brokerLabel}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Unexpected error while verifying connection to {brokerLabel}: {ex.Message}");
            return false;
        }
    }

    public Task DisconnectAsync()
    {
        IProducer<Null, string> producer;
        IProducer<Null, string> altProducer;
        IConsumer<Ignore, byte[]> consumer;

        lock (_connectionLock)
        {
            // cancel any pending operations, including connects that are retried in the background
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();

            producer = _producer;
            altProducer = _altProducer;
            consumer = _consumer;

            _producer = null;
            _altProducer = null;
            _consumer = null;
        }

        try
        {
            if (producer != null)
            {
                Diagnostics.Singleton.Info.ConnectedToBroker = false;

                producer.Flush();
                producer.Dispose();
            }

            if (altProducer != null)
            {
                Diagnostics.Singleton.Info.ConnectedToAltBroker = false;

                altProducer.Flush();
                altProducer.Dispose();
            }

            if (consumer != null)
            {
                consumer.Close();
                consumer.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Error while disconnecting from Kafka broker: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public async Task ConnectAsync(bool altBroker = false)
    {
        // disconnect if still connected
        await DisconnectAsync().ConfigureAwait(false);

        OpenProducer(altBroker);

        // when the alt broker is used for metadata and is also a Kafka broker, this instance owns both producers
        if (!altBroker && Settings.Instance.UseAltBrokerForMetadata && Settings.Instance.AltBrokerType == BrokerType.Kafka)
        {
            OpenProducer(isAlt: true);
        }

        EnsureHealthCheckTimerStarted();
    }

    private void OpenProducer(bool isAlt)
    {
        string label = isAlt ? "alt Kafka broker" : "Kafka broker";
        string brokerUrl = isAlt ? Settings.Instance.AltBrokerUrl : Settings.Instance.BrokerUrl;

        if (string.IsNullOrEmpty(brokerUrl))
        {
            // no broker URL configured = nothing to connect to!
            _logger.LogError($"Broker URL not configured. Cannot connect to {label}!");
            return;
        }

        try
        {
            CancellationToken cancellationToken = _cancellationTokenSource.Token;

            var config = new ProducerConfig
            {
                BootstrapServers = brokerUrl + ":" + (isAlt ? Settings.Instance.AltBrokerPort : Settings.Instance.BrokerPort),
                MessageTimeoutMs = 10000,
                SecurityProtocol = SecurityProtocol.SaslSsl,
                SaslMechanism = SaslMechanism.Plain,
                SaslUsername = isAlt ? Settings.Instance.AltBrokerUsername : Settings.Instance.BrokerUsername,
                SaslPassword = isAlt ? Settings.Instance.AltBrokerPassword : Settings.Instance.BrokerPassword,
                MessageSendMaxRetries = 2, // Reduce internal retries to fail fast and let store-and-forward handle it
                RetryBackoffMs = 100,
                EnableIdempotence = true, // Enable idempotence for exactly-once semantics
                MaxInFlight = 5 // Limit in-flight requests to prevent ordering issues during retries
            };

            IProducer<Null, string> producer = new ProducerBuilder<Null, string>(config)
                .SetErrorHandler(BuildProducerErrorHandler(isAlt))
                .Build();

            if (VerifyBrokerConnection(producer, label))
            {
                ActivateProducer(producer, isAlt, cancellationToken);
            }
            else
            {
                _logger.LogError($"Could not connect to {label}, retrying in the background.");

                // not awaited, as Startup waits for us before starting the telemetry engine
                _ = Task.Run(() => RetryConnectAsync(producer, isAlt, label, cancellationToken));
            }
        }
        catch (Exception ex)
        {
            _logger.LogCritical($"Failed to connect to {label}: {ex.Message}");
        }
    }

    // The producer is only put to use once the broker was reached. Until then, publishing fails immediately
    // and store-and-forward takes over, instead of every message waiting for its timeout.
    private async Task RetryConnectAsync(IProducer<Null, string> producer, bool isAlt, string label, CancellationToken cancellationToken)
    {
        try
        {
            do
            {
                await Task.Delay(ConnectRetryInterval, cancellationToken).ConfigureAwait(false);
            }
            while (!VerifyBrokerConnection(producer, label));

            ActivateProducer(producer, isAlt, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            producer.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogCritical($"Failed to connect to {label}: {ex.Message}");
        }
    }

    private void ActivateProducer(IProducer<Null, string> producer, bool isAlt, CancellationToken cancellationToken)
    {
        lock (_connectionLock)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (isAlt)
            {
                _altProducer = producer;
            }
            else
            {
                _producer = producer;
            }

            SetBrokerConnected(producer, isAlt, true, "connect succeeded");

            if (!isAlt && !string.IsNullOrEmpty(Settings.Instance.BrokerCommandTopic))
            {
                StartCommandConsumer(cancellationToken);
            }
        }
    }

    private void StartCommandConsumer(CancellationToken cancellationToken)
    {
        var conf = new ConsumerConfig
        {
            GroupId = Settings.Instance.PublisherName,
            BootstrapServers = Settings.Instance.BrokerUrl + ":" + Settings.Instance.BrokerPort,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            SecurityProtocol = SecurityProtocol.SaslSsl,
            SaslMechanism = SaslMechanism.Plain,
            SaslUsername = Settings.Instance.BrokerUsername,
            SaslPassword = Settings.Instance.BrokerPassword
        };

        IConsumer<Ignore, byte[]> consumer = new ConsumerBuilder<Ignore, byte[]>(conf).Build();
        _consumer = consumer;

        consumer.Subscribe(Settings.Instance.BrokerCommandTopic);

        // start background task to handle incoming commands
        _ = Task.Run(async () => await HandleCommandAsync(consumer, cancellationToken).ConfigureAwait(false));
    }

    public async Task PublishAsync(byte[] payload)
    {
        if (_producer == null)
        {
            throw new InvalidOperationException("Kafka producer is not connected.");
        }

        Message<Null, string> message = new()
        {
            Headers = new Headers() { { "Content-Type", Encoding.UTF8.GetBytes("application/json") } },
            Value = Encoding.UTF8.GetString(payload)
        };

        await TryPublishAsync(_producer, Settings.Instance.BrokerMessageTopic, message, isAlt: false).ConfigureAwait(false);
    }

    public async Task PublishMetadataAsync(byte[] payload, IReadOnlyDictionary<string, string> cloudEventAttributes = null)
    {
        Headers headers = new Headers() { { "Content-Type", Encoding.UTF8.GetBytes("application/json") } };

        if (cloudEventAttributes != null)
        {
            // CloudEvents binary content mode for Kafka: each attribute is carried as a "ce_"-prefixed header
            // ('datacontenttype' is conveyed by the Content-Type header above).
            foreach (KeyValuePair<string, string> attribute in cloudEventAttributes)
            {
                if (string.Equals(attribute.Key, "datacontenttype", StringComparison.Ordinal))
                {
                    continue;
                }

                headers.Add("ce_" + attribute.Key, Encoding.UTF8.GetBytes(attribute.Value));
            }
        }

        Message<Null, string> message = new()
        {
            Headers = headers,
            Value = Encoding.UTF8.GetString(payload)
        };

        if (Settings.Instance.UseAltBrokerForMetadata && Settings.Instance.AltBrokerType == BrokerType.Kafka)
        {
            if (_altProducer == null)
            {
                throw new InvalidOperationException("Alternate Kafka producer is not connected.");
            }

            await TryPublishAsync(_altProducer, Settings.Instance.BrokerMetadataTopic, message, isAlt: true).ConfigureAwait(false);
        }
        else
        {
            if (_producer == null)
            {
                throw new InvalidOperationException("Kafka producer is not connected.");
            }

            await TryPublishAsync(_producer, Settings.Instance.BrokerMetadataTopic, message, isAlt: false).ConfigureAwait(false);
        }
    }

    public async Task PublishResponseAsync(byte[] payload)
    {
        if (_producer == null)
        {
            throw new InvalidOperationException("Kafka producer is not connected.");
        }

        Message<Null, string> message = new()
        {
            Headers = new Headers() { { "Content-Type", Encoding.UTF8.GetBytes("application/json") } },
            Value = Encoding.UTF8.GetString(payload)
        };

        await TryPublishAsync(_producer, Settings.Instance.BrokerResponseTopic, message, isAlt: false).ConfigureAwait(false);
    }

    // handles all incoming commands form the cloud
    private async Task HandleCommandAsync(IConsumer<Ignore, byte[]> consumer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ResponseModel response = new()
            {
                TimeStamp = DateTime.UtcNow,
            };

            try
            {
                ConsumeResult<Ignore, byte[]> result = consumer.Consume(cancellationToken);

                string requestPayload = Encoding.UTF8.GetString(result.Message.Value);
                _logger.LogInformation($"Received method call with topic: {result.Topic} and payload: {requestPayload}");

                // parse the message
                RequestModel request = JsonConvert.DeserializeObject<RequestModel>(requestPayload);

                // discard messages that are older than 15 seconds
                if (request.TimeStamp < DateTime.UtcNow.AddSeconds(-15))
                {
                    _logger.LogInformation($"Discarding old message with timestamp {request.TimeStamp}");
                    continue;
                }

                response.CorrelationId = request.CorrelationId;

                // route this to the right handler
                if (request.Command == "publishnodes")
                {
                    response.Status = Encoding.UTF8.GetString(await _commandProcessor.PublishNodesAsync(requestPayload).ConfigureAwait(false));
                    response.Success = true;
                }
                else if (request.Command == "unpublishnodes")
                {
                    response.Status = Encoding.UTF8.GetString(await _commandProcessor.UnpublishNodesAsync(requestPayload).ConfigureAwait(false));
                    response.Success = true;
                }
                else if (request.Command == "unpublishallnodes")
                {
                    response.Status = Encoding.UTF8.GetString(await _commandProcessor.UnpublishAllNodesAsync().ConfigureAwait(false));
                    response.Success = true;
                }
                else if (request.Command == "getpublishednodes")
                {
                    response.Status = Encoding.UTF8.GetString(_commandProcessor.GetPublishedNodes());
                    response.Success = true;
                }
                else if (request.Command == "getinfo")
                {
                    response.Status = Encoding.UTF8.GetString(_commandProcessor.GetInfo());
                    response.Success = true;
                }
                else
                {
                    _logger.LogError("Unknown command received: " + result.Topic);
                    response.Status = "Unknown command " + result.Topic;
                    response.Success = false;
                }

                // send response to Kafka broker
                await PublishResponseAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(response))).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                _logger.LogError(ex, "HandleMessageAsync");
                response.Status = ex.Message;
                response.Success = false;

                // send error to Kafka broker
                try
                {
                    await PublishResponseAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(response))).ConfigureAwait(false);
                }
                catch (Exception publishEx)
                {
                    _logger.LogError(publishEx, "Failed to publish error response");
                }
            }
        }
    }
}