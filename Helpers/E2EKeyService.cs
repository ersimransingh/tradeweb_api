using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System;
using System.Formats.Asn1;
using System.IO;
using System.Security.Cryptography;

namespace TradeWeb.API.Service
{
    /// <summary>
    /// Holds the server's long-lived ECDH P-256 key used for E2E encryption.
    ///
    /// The key must stay the same across restarts and across servers behind a load
    /// balancer, otherwise clients holding the old public key cannot talk to the server.
    /// It is loaded from, in order:
    ///   1. E2E:PrivateKey - base64 PKCS#8 (e.g. environment variable E2E__PrivateKey;
    ///                       required when several servers share one URL)
    ///   2. E2E:KeyFile    - path to a file holding the base64 PKCS#8 key
    ///   3. App_Data/e2e-p256.key under the content root, created on first start
    /// </summary>
    public class E2EKeyService
    {
        public ECParameters Parameters { get; }
        public byte[] PublicKey { get; }

        public E2EKeyService(IConfiguration configuration, IWebHostEnvironment environment)
        {
            using (var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                var configuredKey = configuration["E2E:PrivateKey"];
                if (!string.IsNullOrWhiteSpace(configuredKey))
                {
                    ImportKey(ecdh, configuredKey);
                }
                else
                {
                    var keyFile = configuration["E2E:KeyFile"];
                    if (string.IsNullOrWhiteSpace(keyFile))
                    {
                        keyFile = Path.Combine(environment.ContentRootPath, "App_Data", "e2e-p256.key");
                    }
                    LoadOrCreateKeyFile(ecdh, keyFile);
                }

                Parameters = ecdh.ExportParameters(true);
                if (Parameters.Q.X?.Length != 32 || Parameters.Q.Y?.Length != 32)
                {
                    throw new CryptographicException("E2E private key must be a P-256 key.");
                }

                PublicKey = new byte[65];
                PublicKey[0] = 0x04;
                Buffer.BlockCopy(Parameters.Q.X, 0, PublicKey, 1, 32);
                Buffer.BlockCopy(Parameters.Q.Y, 0, PublicKey, 33, 32);
            }
        }

        private static void LoadOrCreateKeyFile(ECDiffieHellman ecdh, string keyFile)
        {
            if (!File.Exists(keyFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(keyFile));
                try
                {
                    // CreateNew fails if another worker process wrote the file first; then load theirs.
                    using (var stream = new FileStream(keyFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream))
                    {
                        writer.Write(Convert.ToBase64String(ecdh.ExportPkcs8PrivateKey()));
                    }
                    return;
                }
                catch (IOException) when (File.Exists(keyFile))
                {
                }
            }

            ImportKey(ecdh, File.ReadAllText(keyFile));
        }

        // Reads the PKCS#8 key ourselves: ImportPkcs8PrivateKey fails in IIS when the app pool's Load User Profile is off.
        private static void ImportKey(ECDiffieHellman ecdh, string base64)
        {
            var pkcs8 = new AsnReader(Convert.FromBase64String(base64.Trim()), AsnEncodingRules.DER).ReadSequence();
            pkcs8.ReadInteger();
            pkcs8.ReadSequence();
            var key = new AsnReader(pkcs8.ReadOctetString(), AsnEncodingRules.DER).ReadSequence();
            key.ReadInteger();
            var d = key.ReadOctetString();
            byte[] q = null;
            while (key.HasData)
            {
                var tag = key.PeekTag();
                if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 1)
                    q = key.ReadSequence(tag).ReadBitString(out _);
                else
                    key.ReadEncodedValue();
            }
            if (d.Length != 32 || q == null || q.Length != 65 || q[0] != 0x04)
                throw new CryptographicException("E2E private key must be a P-256 key.");

            ecdh.ImportParameters(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = d,
                Q = new ECPoint { X = q[1..33], Y = q[33..65] }
            });
        }
    }
}
