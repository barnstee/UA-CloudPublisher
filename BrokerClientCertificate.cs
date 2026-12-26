namespace Opc.Ua.Cloud.Publisher
{
    using Opc.Ua.Cloud.Publisher.Interfaces;
    using System;
    using System.IO;
    using System.Security.Cryptography.X509Certificates;

    /// <summary>
    /// Loads the certificate used to authenticate with a broker: the uploaded custom certificate when
    /// configured, otherwise the OPC UA application certificate.
    /// </summary>
    internal static class BrokerClientCertificate
    {
        public static X509Certificate2 Load(IUAApplication uAApplication, bool useCustomCert)
        {
            if (useCustomCert)
            {
                string filePath = Path.Combine(Directory.GetCurrentDirectory(), "customclientcert");

                // try PFX first, then fall back to a plain certificate file
                try
                {
                    return X509CertificateLoader.LoadPkcs12FromFile(filePath, string.Empty);
                }
                catch
                {
                    return X509CertificateLoader.LoadCertificateFromFile(filePath);
                }
            }

            ApplicationConfiguration configuration = uAApplication.UAApplicationInstance.ApplicationConfiguration;

            // ResolveAsync() doesn't find private keys in directory stores, so load the key explicitly
            using var certificate = CertificateIdentifierResolver.LoadPrivateKeyAsync(
                configuration.SecurityConfiguration.ApplicationCertificate,
                configuration.SecurityConfiguration.CertificatePasswordProvider,
                configuration.ApplicationUri,
                uAApplication.Telemetry).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("The OPC UA application certificate could not be resolved.");

            X509Certificate2 appCert = certificate.AsX509Certificate2()
                ?? throw new InvalidOperationException("Cannot access OPC UA application certificate!");

            if (!OperatingSystem.IsWindows())
            {
                return appCert;
            }

            // the TLS implementation of Windows can't use the ephemeral private key loaded by the OPC UA stack
            return X509CertificateLoader.LoadPkcs12(appCert.Export(X509ContentType.Pkcs12), null);
        }
    }
}
