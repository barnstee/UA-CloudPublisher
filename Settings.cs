namespace Opc.Ua.Cloud.Publisher
{
    using Microsoft.Extensions.Logging;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Converters;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Cloud.Publisher.Interfaces;
    using Opc.Ua.Cloud.Publisher.Models;
    using System;
    using System.IO;
    using System.Text;

    public class Settings
    {
        public Settings()
        {
            // needed for serialization
        }

        public delegate IBrokerClient BrokerResolver(BrokerType brokerType);

        private static Settings _instance = null;
        private static object _instanceLock = new object();

        public static Settings Instance
        {
            get
            {
                if (_instance == null)
                {
                    lock (_instanceLock)
                    {
                        if (_instance == null)
                        {
                            _instance = Load();
                        }
                    }
                }

                return _instance;
            }
            set
            {
                lock (_instanceLock)
                {
                    _instance = value;
                }
            }
        }

        private static Settings Load()
        {
            ILoggerFactory loggerFactory = (ILoggerFactory)Program.AppHost.Services.GetService(typeof(ILoggerFactory));
            ILogger logger = loggerFactory.CreateLogger("Settings");

            try
            {
                string settingsFilePath = Path.Combine(Directory.GetCurrentDirectory(), "settings", "settings.json");
                if (!File.Exists(settingsFilePath))
                {
                    // no file persisted yet
                    logger.LogInformation("Creating new settings file as none was persisted so far.");
                    Settings newInstance = new Settings();
                    newInstance.Save();
                    return newInstance;
                }

                byte[] settingsFile = File.ReadAllBytes(settingsFilePath);
                string settingsJson = Encoding.UTF8.GetString(settingsFile);
                Settings loaded = JsonConvert.DeserializeObject<Settings>(settingsJson);
                if (loaded == null)
                {
                    logger.LogError("Settings file was empty or invalid; using defaults.");
                    Settings newInstance = new Settings();
                    newInstance.Save();
                    return newInstance;
                }

                // settings files written before the alt broker got its own security options used the primary's for both
                if (!JObject.Parse(settingsJson).ContainsKey(nameof(AltUseTLS)))
                {
                    loaded.AltUseTLS = loaded.UseTLS;
                    loaded.AltAllowUntrustedBrokerCertificate = loaded.AllowUntrustedBrokerCertificate;
                    loaded.AltCreateBrokerSASToken = loaded.CreateBrokerSASToken;
                    loaded.AltUseUACertAuth = loaded.UseUACertAuth;
                    loaded.AltUseCustomCertAuth = loaded.UseCustomCertAuth;
                }

                return loaded;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Loading settings file failed. Creating a new one.");
                Settings newInstance = new Settings();
                newInstance.Save();
                return newInstance;
            }
        }

        public void Save()
        {
            ILoggerFactory loggerFactory = (ILoggerFactory)Program.AppHost.Services.GetService(typeof(ILoggerFactory));
            ILogger logger = loggerFactory.CreateLogger("Settings");

            try
            {
                string settingsDirectory = Path.Combine(Directory.GetCurrentDirectory(), "settings");
                if (!Directory.Exists(settingsDirectory))
                {
                    Directory.CreateDirectory(settingsDirectory);
                }

                File.WriteAllBytes(Path.Combine(settingsDirectory, "settings.json"), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(this, Formatting.Indented)));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not store settings file. Settings won't be persisted!");
            }
        }

        public string UAClientCertThumbprint { get; set; } = string.Empty;

        public DateTime UAClientCertExpiry { get; set; } = DateTime.MinValue;

        public string UAIssuerCertThumbprint { get; set; } = string.Empty;

        public DateTime UAIssuerCertExpiry { get; set; } = DateTime.MinValue;

        public string MQTTClientCertThumbprint { get; set; } = "N/A";

        public DateTime MQTTClientCertExpiry { get; set; } = DateTime.MinValue;

        public string PublisherName { get; set; } = "UACloudPublisher";

        public string BrokerUrl { get; set; } = string.Empty;

        public uint BrokerPort { get; set; } = 8883;

        public string BrokerUsername { get; set; } = string.Empty;

        public string BrokerPassword { get; set; } = string.Empty;

        public bool UseAltBrokerForMetadata { get; set; } = false;

        public string AltBrokerUrl { get; set; } = string.Empty;

        public uint AltBrokerPort { get; set; } = 8883;

        public string AltBrokerUsername { get; set; } = string.Empty;

        public string AltBrokerPassword { get; set; } = string.Empty;

        public string BrokerMessageTopic { get; set; } = string.Empty;

        public string BrokerMetadataTopic { get; set; } = string.Empty;

        public bool SendUAMetadata { get; set; } = false;

        public bool SendUAStatus { get; set; } = false;

        public bool SendUAConnection { get; set; } = false;

        public bool SendDiagnosticsMessages { get; set; } = true;

        public uint MetadataSendInterval { get; set; } = 30; // seconds

        public string BrokerCommandTopic { get; set; } = string.Empty;

        public string BrokerDataReceivedTopic { get; set; } = string.Empty;

        public string BrokerResponseTopic { get; set; } = string.Empty;

        public uint BrokerMessageSize { get; set; } = HubMessageSizeMax;

        [JsonConverter(typeof(StringEnumConverter))]
        public BrokerType BrokerType { get; set; } = BrokerType.MQTT;

        [JsonConverter(typeof(StringEnumConverter))]
        public BrokerType AltBrokerType { get; set; } = BrokerType.MQTT;

        // Read-only support for settings files written before the broker type became selectable.
        [JsonProperty("UseKafka")]
        private bool LegacyUseKafka
        {
            set
            {
                if (value)
                {
                    BrokerType = BrokerType.Kafka;
                }
            }
        }

        [JsonProperty("UseKafkaForAlt")]
        private bool LegacyUseKafkaForAlt
        {
            set
            {
                if (value)
                {
                    AltBrokerType = BrokerType.Kafka;
                }
            }
        }

        public bool CreateBrokerSASToken { get; set; } = false;

        public bool UseTLS { get; set; } = true;

        // Accept broker TLS certificates that fail chain validation (self-signed or
        // signed by a private CA). Defaults to false so certificate validation stays
        // strict unless explicitly opted out of, e.g. for an in-cluster test broker.
        public bool AllowUntrustedBrokerCertificate { get; set; } = false;

        public bool UseUACertAuth { get; set; } = false;

        public bool UseCustomCertAuth { get; set; } = false;

        public bool AltUseTLS { get; set; } = true;

        public bool AltAllowUntrustedBrokerCertificate { get; set; } = false;

        public bool AltCreateBrokerSASToken { get; set; } = false;

        public bool AltUseUACertAuth { get; set; } = false;

        public bool AltUseCustomCertAuth { get; set; } = false;

        public BrokerSecurityOptions GetBrokerSecurityOptions(bool isAlt)
        {
            return isAlt
                ? new BrokerSecurityOptions(AltUseTLS, AltAllowUntrustedBrokerCertificate, AltCreateBrokerSASToken, AltUseUACertAuth, AltUseCustomCertAuth)
                : new BrokerSecurityOptions(UseTLS, AllowUntrustedBrokerCertificate, CreateBrokerSASToken, UseUACertAuth, UseCustomCertAuth);
        }

        public bool UseReverseConnect { get; set; } = false;

        public bool AutoPublishAllWoTProperties { get; set; } = false;

        public bool PushCertsBeforePublishing { get; set; } = false;

        public uint InternalQueueCapacity { get; set; } = 1000; // records

        public uint DefaultSendIntervalSeconds { get; set; } = 1;

        public uint DiagnosticsLoggingInterval { get; set; } = 30; // seconds

        public uint DefaultOpcSamplingInterval { get; set; } = 500;

        public uint DefaultOpcPublishingInterval { get; set; } = 1000;

        public int UAStackTraceMask { get; set; } = 645; // Error, Trace, StartStop, Security

        public bool ReversiblePubSubEncoding { get; set; } = false;

        public bool OmitNetworkMessageHeader { get; set; } = false;

        public bool UseCloudEventsMetadataHeader { get; set; } = false;

        public bool AutoLoadPersistedNodes { get; set; } = false;

        public bool AddBrowsePathToName { get; set; } = false;

        public string AzureOpenAIAPIEndpoint { get; set; } = string.Empty;

        public string AzureOpenAIAPIKey { get; set; } = string.Empty;

        public string AzureOpenAIDeploymentName { get; set; } = string.Empty;

        public const uint ReconnectIntervalMs = 10000;
        public const uint MaxMissedKeepAlives = 3;
        public const int MaxResponsePayloadLength = (128 * 1024) - 256;
        public const uint HubMessageSizeMax = 256 * 1024;
    }
}
