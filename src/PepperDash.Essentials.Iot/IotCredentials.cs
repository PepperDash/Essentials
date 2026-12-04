using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The device certificate, its private key and the optional root CA. The private key is read only from the
/// processor's encrypted secret store (<see cref="CrestronSecureStorageSecretsProvider"/>). The device certificate and
/// the root CA are public: each is read from its file in the program's <c>iot</c> folder
/// (<c>/user/program&lt;slot&gt;/iot/</c>) when the file is there, else from the store. They are loaded with
/// essentials-devtools; config never holds them. Read at program start and by the <c>iotreload</c> console command.
/// Never logged or printed.
/// </summary>
/// <remarks>The key and file names are provisional until the team settles them.</remarks>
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
    /// The device certificate's private key (PEM). Only ever read from the store.
    /// </summary>
    public const string PrivateKeyKey = "iot.device.key";

    /// <summary>
    /// Optional: the root CA (PEM, Amazon Root CA 1) for AWS IoT Core and the Greengrass discovery API. When absent
    /// the processor's trust store is used.
    /// </summary>
    public const string RootCaKey = "iot.rootca";

    /// <summary>
    /// The folder, under the program's file folder, that holds the public certificate files.
    /// </summary>
    public const string FolderName = "iot";

    /// <summary>
    /// The device certificate file in <see cref="FolderName"/>; read before <see cref="CertificateKey"/>.
    /// </summary>
    public const string CertificateFile = "device.pem.crt";

    /// <summary>
    /// The root CA file in <see cref="FolderName"/>; read before <see cref="RootCaKey"/>.
    /// </summary>
    public const string RootCaFile = "AmazonRootCA1.pem";

    /// <summary>
    /// What <see cref="RootCaSource"/> says when neither the file nor the store has a root CA.
    /// </summary>
    public const string TrustStoreSource = "the processor's trust store";

    public string CertificatePem { get; }

    public string PrivateKeyPem { get; }

    /// <summary>
    /// Null when neither the folder nor the store has one.
    /// </summary>
    public string RootCaPem { get; }

    /// <summary>
    /// Where the device certificate came from: a file path, or the store. For status and log lines.
    /// </summary>
    public string CertificateSource { get; }

    /// <summary>
    /// Where the root CA came from: a file path, the store, or <see cref="TrustStoreSource"/>.
    /// </summary>
    public string RootCaSource { get; }

    internal IotCredentials(string certificatePem, string privateKeyPem, string rootCaPem)
        : this(certificatePem, privateKeyPem, rootCaPem, StoreSource, rootCaPem == null ? TrustStoreSource : StoreSource)
    {
    }

    private IotCredentials(string certificatePem, string privateKeyPem, string rootCaPem, string certificateSource,
        string rootCaSource)
    {
        CertificatePem = certificatePem;
        PrivateKeyPem = privateKeyPem;
        RootCaPem = rootCaPem;
        CertificateSource = certificateSource;
        RootCaSource = rootCaSource;
    }

    private static string StoreSource => $"the {ProviderKey} store";

    /// <summary>
    /// The folder the public certificate files are read from: <paramref name="fileFolder"/>/<see cref="FolderName"/>.
    /// Null when there is no file folder.
    /// </summary>
    public static string CertificateFolder(string fileFolder) =>
        string.IsNullOrWhiteSpace(fileFolder) ? null : Path.Combine(fileFolder, FolderName);

    /// <summary>
    /// Reads the credentials from the store only. See <see cref="Read(Func{string, string}, string, out IReadOnlyList{string})"/>.
    /// </summary>
    public static IotCredentials Read(Func<string, string> readSecret, out IReadOnlyList<string> problems) =>
        Read(readSecret, null, out problems);

    /// <summary>
    /// Reads the credentials and checks they can be used: the certificate and root CA from their files in
    /// <paramref name="certificateFolder"/> when there, else with <paramref name="readSecret"/>; the private key only
    /// with <paramref name="readSecret"/>. Null, with one message per problem in <paramref name="problems"/>, when
    /// the certificate or key is missing or unreadable, or a root CA is present but unreadable. A file that is there
    /// but empty or unreadable is a problem; the store is not tried in its place. Messages name keys and files, never
    /// values.
    /// </summary>
    /// <param name="readSecret">Reads one secret by key; null when it is not in the store.</param>
    /// <param name="certificateFolder">The folder of public certificate files, or null to read only the store.</param>
    /// <param name="problems">What is wrong; empty when the credentials can be used.</param>
    public static IotCredentials Read(Func<string, string> readSecret, string certificateFolder,
        out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        problems = found;

        var certificate = ReadPublic(readSecret, certificateFolder, CertificateFile, CertificateKey, found, out var certificateSource);
        var privateKey = ReadOne(readSecret, PrivateKeyKey, found);
        var rootCa = ReadPublic(readSecret, certificateFolder, RootCaFile, RootCaKey, found, out var rootCaSource);

        if (string.IsNullOrWhiteSpace(certificate) && certificateSource == null)
            found.Add($"{CertificateKey} is not in the {ProviderKey} store{NoFile(certificateFolder, CertificateFile)}: " +
                "load it with essentials-devtools, then run iotreload");
        if (string.IsNullOrWhiteSpace(privateKey))
            found.Add($"{PrivateKeyKey} is not in the {ProviderKey} store: load it with essentials-devtools, then run iotreload");
        if (found.Count > 0) return null;

        try
        {
            using (IotMqttConnection.LoadClientCertificate(certificate, privateKey)) { }
        }
        catch (InvalidOperationException ex)
        {
            found.Add($"{Label(certificateSource, CertificateKey)} and {PrivateKeyKey}: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(rootCa))
        {
            rootCa = null;
            rootCaSource = TrustStoreSource;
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
                found.Add($"{Label(rootCaSource, RootCaKey)} cannot be read as a PEM certificate: {ex.Message}");
            }
        }

        return found.Count > 0 ? null : new IotCredentials(certificate, privateKey, rootCa, certificateSource, rootCaSource);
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

    /// <summary>
    /// A public certificate: the file when it is there, else the secret. <paramref name="source"/> is the file path,
    /// the store, or null when neither has it.
    /// </summary>
    private static string ReadPublic(Func<string, string> readSecret, string folder, string fileName, string key,
        List<string> problems, out string source)
    {
        var path = folder == null ? null : Path.Combine(folder, fileName);
        if (path != null && File.Exists(path))
        {
            source = path;
            try
            {
                var pem = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(pem)) problems.Add($"{path} is empty");
                return pem;
            }
            catch (Exception ex)
            {
                problems.Add($"{path} could not be read: {ex.Message}");
                return null;
            }
        }

        var value = ReadOne(readSecret, key, problems);
        source = string.IsNullOrWhiteSpace(value) ? null : StoreSource;
        return value;
    }

    /// <summary>
    /// The key name when the value came from the store, else the file path.
    /// </summary>
    private static string Label(string source, string key) => source == StoreSource ? key : source;

    private static string NoFile(string folder, string fileName) =>
        folder == null ? "" : $" and there is no {Path.Combine(folder, fileName)}";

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
