using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using TradeWeb.API.Service;

namespace TradeWeb.API.Filters
{
    public class E2EContext
    {
        public byte[] AesKey { get; set; }
    }

    /// <summary>
    /// Decrypts E2E requests (ECDH P-256 + AES-256-GCM) and, depending on E2E:Enforce,
    /// rejects requests that are not encrypted.
    ///
    /// E2E:Enforce
    ///   Off    (default) encryption optional, same as before
    ///   Mobile mobile requests (JWT role TradeMobile or "RequestFrom":"M") must be encrypted
    ///   All    every request must be encrypted (web must be built with E2E=true and APIENCDATA=Y)
    /// The public bootstrap call (Option "InitializeLogin" on /InitializeLogin) is always allowed in plain.
    ///
    /// Replay protection: the client sends X-E2E-Timestamp (Unix ms) and uses it as AES-GCM
    /// associated data, so it cannot be altered. The server rejects timestamps outside
    /// E2E:MaxClockSkewSeconds (default 300) and any client public key seen before in that
    /// window (clients use a fresh key pair per request). Required whenever enforcement applies.
    /// </summary>
    public class E2EDecryptFilter : IAsyncActionFilter
    {
        public const string E2EContextKey = "E2E";
        public const string RequestEncryptedHeader = "x-e2e-request-encrypted";
        public const string TimestampHeader = "x-e2e-timestamp";
        public const string ErrorHeader = "x-e2e-error";

        private static readonly object ReplayLock = new object();
        private static readonly Regex RequestFromMobile = new Regex(@"\\?""RequestFrom\\?""\s*:\s*\\?""M\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BootstrapOption = new Regex(@"""Option""\s*:\s*""InitializeLogin""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly E2EKeyService _e2eKeyService;
        private readonly IMemoryCache _cache;
        private readonly string _enforce;
        private readonly int _maxSkewSeconds;

        public E2EDecryptFilter(E2EKeyService e2eKeyService, IMemoryCache cache, IConfiguration configuration)
        {
            _e2eKeyService = e2eKeyService;
            _cache = cache;
            _enforce = (configuration["E2E:Enforce"] ?? "Off").Trim();
            _maxSkewSeconds = int.TryParse(configuration["E2E:MaxClockSkewSeconds"], out var skew) && skew > 0 ? skew : 300;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var request = context.HttpContext.Request;
            request.EnableBuffering();
            request.Body.Position = 0;
            string requestBody;
            using (var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true))
            {
                requestBody = await reader.ReadToEndAsync();
            }
            request.Body.Position = 0;

            bool isEncrypted = request.Headers.TryGetValue(E2EEncryptionHelper.PublicKeyHeader, out var publicKeyValue) &&
                               request.Headers.TryGetValue(RequestEncryptedHeader, out var encryptedValue) &&
                               encryptedValue.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) &&
                               !string.IsNullOrWhiteSpace(requestBody);

            if (!isEncrypted)
            {
                if (IsEnforced(context, requestBody))
                {
                    Reject(context, "required");
                    return;
                }

                if (!string.IsNullOrEmpty(publicKeyValue.ToString()) && TryDeriveKey(publicKeyValue.ToString(), out var plainAesKey))
                {
                    // Plain request that still asks for an encrypted response (allowed only when not enforced).
                    context.HttpContext.Items[E2EContextKey] = new E2EContext { AesKey = plainAesKey };
                }

                await next();
                return;
            }

            if (!TryDeriveKey(publicKeyValue.ToString(), out var aesKey))
            {
                Reject(context, "invalid");
                return;
            }

            byte[] associatedData = null;
            string timestamp = request.Headers.TryGetValue(TimestampHeader, out var timestampValue) ? timestampValue.ToString().Trim() : "";
            if (timestamp.Length > 0)
            {
                if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var sentAtMs) ||
                    Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentAtMs) > _maxSkewSeconds * 1000L)
                {
                    Reject(context, "stale");
                    return;
                }
                associatedData = Encoding.UTF8.GetBytes(timestamp);
            }

            string decryptedBody;
            try
            {
                decryptedBody = E2EEncryptionHelper.Decrypt(aesKey, requestBody, associatedData);
            }
            catch
            {
                Reject(context, "invalid");
                return;
            }

            if (associatedData == null && IsEnforced(context, decryptedBody))
            {
                Reject(context, "timestamp-required");
                return;
            }

            if (associatedData != null && !RegisterOnce(publicKeyValue.ToString()))
            {
                Reject(context, "replay");
                return;
            }

            request.Body = new MemoryStream(Encoding.UTF8.GetBytes(decryptedBody));
            request.Body.Position = 0;
            context.HttpContext.Items[E2EContextKey] = new E2EContext { AesKey = aesKey };

            await next();
        }

        private bool TryDeriveKey(string publicKeyBase64, out byte[] aesKey)
        {
            aesKey = null;
            try
            {
                var clientPublicKey = Convert.FromBase64String(publicKeyBase64);
                var sharedSecret = E2EEncryptionHelper.DeriveSharedSecret(_e2eKeyService.Parameters, clientPublicKey);
                aesKey = E2EEncryptionHelper.DeriveAesKey(sharedSecret);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsEnforced(ActionExecutingContext context, string plainBody)
        {
            bool all = _enforce.Equals("All", StringComparison.OrdinalIgnoreCase);
            bool mobile = _enforce.Equals("Mobile", StringComparison.OrdinalIgnoreCase);
            if (!all && !mobile)
            {
                return false;
            }

            var action = context.ActionDescriptor.RouteValues.TryGetValue("action", out var a) ? a : "";
            if (string.Equals(action, "InitializeLogin", StringComparison.OrdinalIgnoreCase) &&
                plainBody != null && BootstrapOption.IsMatch(plainBody))
            {
                return false;
            }

            if (all)
            {
                return true;
            }

            return context.HttpContext.User?.IsInRole("TradeMobile") == true ||
                   (plainBody != null && RequestFromMobile.IsMatch(plainBody));
        }

        /// <summary>Returns false if this client public key was already used inside the replay window.</summary>
        private bool RegisterOnce(string clientPublicKey)
        {
            var cacheKey = "e2e-replay:" + clientPublicKey;
            lock (ReplayLock)
            {
                if (_cache.TryGetValue(cacheKey, out _))
                {
                    return false;
                }
                _cache.Set(cacheKey, true, TimeSpan.FromSeconds(_maxSkewSeconds * 2L));
                return true;
            }
        }

        private static void Reject(ActionExecutingContext context, string reason)
        {
            context.HttpContext.Response.Headers[ErrorHeader] = reason;
            context.Result = new BadRequestObjectResult(new { success = false, message = "Request could not be processed." });
        }
    }
}
