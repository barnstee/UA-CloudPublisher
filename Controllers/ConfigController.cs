
namespace Opc.Ua.Cloud.Publisher.Controllers
{
    using Microsoft.AspNetCore.Http;
    using Microsoft.AspNetCore.Mvc;
    using Opc.Ua.Cloud.Publisher.Interfaces;
    using Opc.Ua.Cloud.Publisher.Models;
    using System;
    using System.IO;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading.Tasks;

    public class ConfigController : Controller
    {
        private IBrokerClient _brokerClient;
        private IBrokerClient _alternativeBrokerClient;

        private readonly IMessageProcessor _messageProcessor;
        private readonly Settings.BrokerResolver _brokerResolver;
        private readonly IMessagePublisher _messagePublisher;

        public ConfigController(Settings.BrokerResolver brokerResolver, IMessageProcessor messageProcessor, IMessagePublisher messagePublisher)
        {
            _brokerResolver = brokerResolver;
            _brokerClient = _brokerResolver(Settings.Instance.BrokerType);
            _messageProcessor = messageProcessor;
            _messagePublisher = messagePublisher;
        }

        public IActionResult Index()
        {
            return View("Index", Settings.Instance);
        }

        [HttpGet]
        public ActionResult Privacy()
        {
            return View("Privacy");
        }

        [HttpPost]
        public async Task<ActionResult> LocalCertOpen(IFormFile file)
        {
            try
            {
                if (file == null)
                {
                    throw new ArgumentException("No cert file specified!");
                }

                if (file.Length == 0)
                {
                    throw new ArgumentException("Invalid cert file specified!");
                }

                // file name validation
                new FileInfo(file.FileName);

                // store the cert on the webserver
                string filePath = Path.Combine(Directory.GetCurrentDirectory(), "customclientcert");
                using (FileStream stream = new FileStream(filePath, FileMode.Create))
                {
                    await file.CopyToAsync(stream).ConfigureAwait(false);
                }

                // update cert file hash and expiry
                X509Certificate2 cert;
                if (file.FileName.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase))
                {
                    cert = X509CertificateLoader.LoadPkcs12FromFile(filePath, string.Empty);
                }
                else
                {
                    cert = X509CertificateLoader.LoadCertificateFromFile(filePath);
                }

                Settings.Instance.MQTTClientCertThumbprint = cert.Thumbprint;
                Settings.Instance.MQTTClientCertExpiry = cert.NotAfter;
                Settings.Instance.Save();
            }
            catch (Exception ex)
            {
                Settings.Instance.MQTTClientCertThumbprint = ex.Message;
                Settings.Instance.MQTTClientCertExpiry = DateTime.MinValue;
            }

            return View("Index", Settings.Instance);
        }

        [HttpPost]
        public async Task<IActionResult> ApplyAsync(Settings settings)
        {
            if (ModelState.IsValid)
            {
                Settings.Instance = settings;
                Settings.Instance.Save();

                // disconnect all other broker kinds, so that a previously selected broker doesn't keep
                // receiving commands or updating the connection status
                foreach (BrokerType brokerType in Enum.GetValues<BrokerType>())
                {
                    if (brokerType != Settings.Instance.BrokerType)
                    {
                        await _brokerResolver(brokerType).DisconnectAsync().ConfigureAwait(false);
                    }
                }

                _brokerClient = _brokerResolver(Settings.Instance.BrokerType);

                // check if we need a second broker (for receiving UA over MQTT,
                // or for sending metadata via a different broker kind than the primary)
                bool altKindDiffersForMetadata = Settings.Instance.UseAltBrokerForMetadata && (Settings.Instance.AltBrokerType != Settings.Instance.BrokerType);
                _alternativeBrokerClient = altKindDiffersForMetadata ? _brokerResolver(Settings.Instance.AltBrokerType) : null;

                // update the routing before connecting, so that no metadata is sent to the primary broker in the meantime
                _messagePublisher.ApplyNewClient(_brokerClient);
                _messagePublisher.ApplyAltClient(_alternativeBrokerClient);

                // reconnect to broker with new settings
                await _brokerClient.ConnectAsync().ConfigureAwait(false);

                if (_alternativeBrokerClient != null)
                {
                    await _alternativeBrokerClient.ConnectAsync(true).ConfigureAwait(false);
                }

                // clear metadata message cache
                _messageProcessor.ClearMetadataMessageCache();
            }

            return View("Index", Settings.Instance);
        }
    }
}
