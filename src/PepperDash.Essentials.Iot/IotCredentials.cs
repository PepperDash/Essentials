using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The device certificate, its private key and the optional root CA, read only from the processor's encrypted secret
/// store (<see cref="CrestronSecureStorageSecretsProvider"/>), under fixed keys. They are loaded there with
/// essentials-devtools; config never holds them and they are never read from a file. Read at program start and by
/// the <c>iotreload</c> console command. Never logged or printed.
/// </summary>
/// <remarks>The key names are provisional until the team settles them.</remarks>
internal sealed class IotCredentials
{
    /// <summary>
    /// The secret store the credentials are read from.
    /// </summary>
    public const string ProviderKey = CrestronSecureStorageSecretsProvider.DefaultKey;

    /// <summary>
    /// The device certificate (PEM).
    /// </summary>
    public const string CertificateKey = "iot.device.cert";

    /// <summary>
    /// The device certificate's private key (PEM).
    /// </summary>
    public const string PrivateKeyKey = "iot.device.key";

    /// <summary>
    /// Optional, direct mode only: the root CA (PEM, Amazon Root CA 1). When absent the processor's trust store is used.
    /// </summary>
    public const string RootCaKey = "iot.rootca";

    public string CertificatePem { get; }

    public string PrivateKeyPem { get; }

    /// <summary>
    /// Null when the store has none.
    /// </summary>
    public string RootCaPem { get; }

    internal IotCredentials(string certificatePem, string privateKeyPem, string rootCaPem)
    {
        CertificatePem = certificatePem;
        PrivateKeyPem = privateKeyPem;
        RootCaPem = rootCaPem;
    }

    /// <summary>
    /// Reads the credentials with <paramref name="readSecret"/> and checks they can be used. Null, with one message per
    /// problem in <paramref name="problems"/>, when the certificate or key is missing or unreadable, or a root CA is
    /// present but unreadable. Messages name keys, never values.
    /// </summary>
    /// <param name="readSecret">Reads one secret by key; null when it is not in the store.</param>
    /// <param name="problems">What is wrong; empty when the credentials can be used.</param>
    public static IotCredentials Read(Func<string, string> readSecret, out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        problems = found;

        var certificate = ReadOne(readSecret, CertificateKey, found);
        var privateKey = ReadOne(readSecret, PrivateKeyKey, found);
        var rootCa = ReadOne(readSecret, RootCaKey, found);

        if (string.IsNullOrWhiteSpace(certificate))
            found.Add($"{CertificateKey} is not in the {ProviderKey} store: load it with essentials-devtools, then run iotreload");
        if (string.IsNullOrWhiteSpace(privateKey))
            found.Add($"{PrivateKeyKey} is not in the {ProviderKey} store: load it with essentials-devtools, then run iotreload");
        if (found.Count > 0) return null;

        try
        {
            using (IotMqttConnection.LoadClientCertificate(certificate, privateKey)) { }
        }
        catch (InvalidOperationException ex)
        {
            found.Add($"{CertificateKey} and {PrivateKeyKey}: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(rootCa))
        {
            rootCa = null;
        }
        else
        {
            try
            {
                using (X509Certificate2.CreateFromPem(rootCa)) { }
            }
            catch (Exception ex)
            {
                // The exception text is about the format, not the value.
                found.Add($"{RootCaKey} cannot be read as a PEM certificate: {ex.Message}");
            }
        }

        return found.Count > 0 ? null : new IotCredentials(certificate, privateKey, rootCa);
    }

    /// <summary>
    /// Reads one secret from <see cref="ProviderKey"/>. Throws when the store is not available on this processor.
    /// </summary>
    public static string ReadFromSecureStore(string key)
    {
        var provider = SecretsManager.GetSecretProviderByKey(ProviderKey)
            ?? throw new InvalidOperationException($"the {ProviderKey} store is not available on this processor");

        return provider.GetSecret(key)?.Value as string;
    }

    private static string ReadOne(Func<string, string> readSecret, string key, List<string> problems)
    {
        try
        {
            return readSecret(key);
        }
        catch (Exception ex)
        {
            problems.Add($"{key} could not be read: {ex.Message}");
            return null;
        }
    }
}
