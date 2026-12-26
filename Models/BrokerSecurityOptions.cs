namespace Opc.Ua.Cloud.Publisher.Models
{
    /// <summary>
    /// The TLS and authentication options of either the primary or the alternative broker.
    /// </summary>
    public record BrokerSecurityOptions(
        bool UseTLS,
        bool AllowUntrustedCertificate,
        bool CreateSASToken,
        bool UseUACertAuth,
        bool UseCustomCertAuth)
    {
        public bool UseCertAuth => UseUACertAuth || UseCustomCertAuth;
    }
}
