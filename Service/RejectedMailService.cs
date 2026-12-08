using MailKit;
using MailKit.Net.Pop3;
using MailKit.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MimeKit;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using TradeWeb.API.Repository;

namespace TradeWeb.API.Service
{
#nullable disable
    /// <summary>
    /// Rejected Mail Management: reads bounced mails from the POP3 mailbox saved in tbl_RejectedMailSettings.
    /// stpr_RejectedMailManagement (Option RejectedMailFetch) puts a one-time FetchId in that table and calls
    /// api/Main/FetchRejectedMail with it. The mails are written back to the same row, never to the HTTP response,
    /// so the endpoint gives nothing to a caller who is not the stored procedure.
    /// Mails are only read; nothing is deleted from the mailbox.
    /// </summary>
    public class RejectedMailService
    {
        // One call stops at SoftLimit (or MailsPerCall) and returns a cursor; the page calls again to continue.
        // HardLimit must stay below the 120 s the stored procedure waits.
        private static readonly TimeSpan SoftLimit = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan HardLimit = TimeSpan.FromSeconds(90);
        private const int MailsPerCall = 100;
        private const int HeaderBatch = 100;
        private const int MaxMailBytes = 25 * 1024 * 1024;

        private readonly UtilityCommon _utility;
        private readonly IConfiguration _configuration;
        private readonly ILogger<RejectedMailService> _logger;

        public RejectedMailService(UtilityCommon utility, IConfiguration configuration, ILogger<RejectedMailService> logger)
        {
            _utility = utility;
            _configuration = configuration;
            _logger = logger;
        }

        public sealed class Pop3Settings
        {
            public string Host;
            public int Port;
            /// <summary>SSL, STARTTLS or NONE</summary>
            public string Security;
            public string User;
            public string Password;
        }

        public sealed class RejectedMail
        {
            public string DocSrNo = "", From = "", To = "", Subject = "", Message = "";
            public DateTime Date;
            public bool Bounce;
        }

        public sealed class MailboxResult
        {
            public List<RejectedMail> Mails = new List<RejectedMail>();
            public int MailsRead, NoRefNo, TooLarge;
            /// <summary>Set when there is more to read: position to continue after.</summary>
            public string Cursor = "";
        }

        // ---------------------------------- fetch ----------------------------------

        /// <summary>False when the FetchId is unknown, already used or too old.</summary>
        public async Task<bool> FetchAsync(Guid fetchId)
        {
            string connectionString = _utility.GetConnectionStr();
            Pop3Settings cfg;
            DateTime from;
            string after, encryptedPassword;

            using (var conn = new SqlConnection(connectionString))
            using (var cmd = new SqlCommand(
                @"UPDATE dbo.tbl_RejectedMailSettings
                  SET FetchStatus = 'R'
                  OUTPUT inserted.Pop3Host, inserted.Pop3Port, inserted.Pop3Security, inserted.Pop3User, inserted.Pop3Password,
                         inserted.FetchFrom, inserted.FetchAfter
                  WHERE FetchId = @id AND FetchStatus = 'P' AND FetchStart > DATEADD(MINUTE, -2, GETDATE())", conn))
            {
                cmd.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = fetchId;
                await conn.OpenAsync();
                using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return false;
                cfg = new Pop3Settings
                {
                    Host = r["Pop3Host"].ToString().Trim(),
                    Port = Convert.ToInt32(r["Pop3Port"]),
                    Security = r["Pop3Security"].ToString().Trim(),
                    User = r["Pop3User"].ToString().Trim()
                };
                encryptedPassword = r["Pop3Password"].ToString();
                from = _utility.stod(r["FetchFrom"].ToString());
                after = r["FetchAfter"].ToString().Trim();
            }

            string data = null, error = "";
            try
            {
                cfg.Password = DecryptPassword(encryptedPassword);
                using var timeout = new CancellationTokenSource(HardLimit);
                data = ToXml(await ReadMailboxAsync(cfg, from, after, timeout.Token));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Rejected mail fetch failed");
                error = Explain(ex);
            }

            using (var conn = new SqlConnection(connectionString))
            using (var cmd = new SqlCommand(
                @"UPDATE dbo.tbl_RejectedMailSettings
                  SET FetchStatus = @status, FetchData = @data, FetchError = @error
                  WHERE FetchId = @id AND FetchStatus = 'R'", conn))
            {
                cmd.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = fetchId;
                cmd.Parameters.Add("@status", SqlDbType.Char, 1).Value = data == null ? "E" : "D";
                cmd.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = (object)data ?? DBNull.Value;
                cmd.Parameters.Add("@error", SqlDbType.VarChar, 500).Value = Cut(error, 500);
                await conn.OpenAsync();
                await cmd.ExecuteNonQueryAsync();
            }
            return true;
        }

        public static async Task<MailboxResult> ReadMailboxAsync(Pop3Settings cfg, DateTime from, string after, CancellationToken ct)
        {
            var watch = Stopwatch.StartNew();
            var result = new MailboxResult();

            using var client = new Pop3Client();
            // the certificate is still checked; only the CRL/OCSP lookup, which servers without internet access fail, is off
            client.CheckCertificateRevocation = false;
            await client.ConnectAsync(cfg.Host, cfg.Port, cfg.Security switch
            {
                "NONE" => SecureSocketOptions.None,
                "STARTTLS" => SecureSocketOptions.StartTls,
                _ => SecureSocketOptions.SslOnConnect
            }, ct);
            await client.AuthenticateAsync(cfg.User, cfg.Password, ct);

            int count = client.Count;
            if (count > 0)
            {
                IList<string> uids = null;
                try { uids = await client.GetMessageUidsAsync(ct); }
                catch (NotSupportedException) { }           // the message number is used instead
                IList<int> sizes = await client.GetMessageSizesAsync(ct);
                var headers = new Dictionary<int, HeaderList>();

                int start = CursorIndex(after, uids) + 1;
                if (start == 0)
                {
                    // No cursor: mailboxes are in order of arrival, so go back from the newest mail
                    // until a whole batch is older than the From date.
                    start = count;
                    for (int end = count; end > 0;)
                    {
                        int first = Math.Max(0, end - HeaderBatch);
                        var batch = await ReadHeadersAsync(client, first, end - first, ct);
                        int oldest = -1;
                        for (int i = batch.Count - 1; i >= 0; i--)
                        {
                            if (MailDate(batch[i]) < from) continue;
                            headers[first + i] = batch[i];
                            oldest = first + i;
                        }
                        if (oldest < 0) break;
                        start = oldest;
                        end = first;
                        if (end > 0 && watch.Elapsed > SoftLimit)
                            throw new MailFetchException("There are too many mails since " + from.ToString("dd/MM/yyyy") + ". Choose a later date.");
                    }
                }

                for (int i = start; i < count; i++)
                {
                    if (!headers.Remove(i, out HeaderList h))
                    {
                        int n = Math.Min(HeaderBatch, count - i);
                        var batch = await ReadHeadersAsync(client, i, n, ct);
                        for (int k = 0; k < n; k++) headers[i + k] = batch[k];
                        headers.Remove(i, out h);
                    }

                    if (MailDate(h) >= from)
                    {
                        result.MailsRead++;
                        if (MayBeBounce(h))
                        {
                            if (sizes[i] > MaxMailBytes) result.TooLarge++;
                            else
                            {
                                using MimeMessage message = await client.GetMessageAsync(i, ct);
                                RejectedMail mail = Parse(message);
                                if (mail.Bounce && mail.DocSrNo == "") result.NoRefNo++;
                                else if (mail.Bounce) result.Mails.Add(mail);
                            }
                        }
                    }

                    if (i < count - 1 && (result.Mails.Count >= MailsPerCall || watch.Elapsed > SoftLimit))
                    {
                        result.Cursor = Convert.ToHexString(Encoding.UTF8.GetBytes(uids != null ? "U" + uids[i] : "N" + i));
                        break;
                    }
                }
            }

            try { await client.DisconnectAsync(true, ct); } catch (Exception) { }   // everything is read already
            return result;
        }

        /// <summary>All headers of some mails. Pop3Client.GetMessageHeaders leaves out Content-Type, which tells a delivery report.</summary>
        private static async Task<List<HeaderList>> ReadHeadersAsync(Pop3Client client, int first, int count, CancellationToken ct)
        {
            var list = new List<HeaderList>(count);
            foreach (System.IO.Stream stream in await client.GetStreamsAsync(first, count, true, ct))
                using (stream) list.Add(await HeaderList.LoadAsync(stream, ct));
            return list;
        }

        /// <summary>Index of the mail the last call stopped at; -1 when there is none (or it was deleted since).</summary>
        private static int CursorIndex(string cursor, IList<string> uids)
        {
            if (string.IsNullOrEmpty(cursor)) return -1;
            string value;
            try { value = Encoding.UTF8.GetString(Convert.FromHexString(cursor)); }
            catch (FormatException) { return -1; }
            if (value.StartsWith('U')) return uids?.IndexOf(value.Substring(1)) ?? -1;
            return value.StartsWith('N') && int.TryParse(value.AsSpan(1), out int i) && i >= 0 ? i : -1;
        }

        // ---------------------------------- mail rules ----------------------------------
        // Documents are mailed with "{REFNO:<dd_srno>}" in the subject (VB frmDispatchDoc).

        private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex RefNo = new Regex(@"REFNO\s*:\s*([0-9]{1,18})", Rx);
        private static readonly Regex BounceSubject = new Regex(@"undeliver|delivery (status notification|failure|has failed|failed)|returned (mail|to sender)|failure notice|mail delivery (failed|failure|system)|could not be delivered|message not delivered", Rx);
        private static readonly Regex BounceSender = new Regex(@"mailer-daemon|postmaster|mail delivery (sub)?system|microsoft outlook|microsoftexchange", Rx);
        private static readonly Regex Delay = new Regex(@"\bdelay(ed)?\b|will (keep|continue) (trying|to try)", Rx);
        private static readonly Regex Address = new Regex(@"[\w.!#$%&'*+/=?^`{|}~-]+@[\w-]+(?:\.[\w-]+)+", Rx);

        private static bool IsReadReceipt(string contentType) =>
            (contentType ?? "").Contains("disposition-notification", StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeBounce(HeaderList h) =>
            BounceSender.IsMatch(h[HeaderId.From] ?? "") || BounceSubject.IsMatch(h[HeaderId.Subject] ?? "") || h["X-Failed-Recipients"] != null;

        /// <summary>Headers only: is the whole mail worth downloading?</summary>
        private static bool MayBeBounce(HeaderList h) =>
            !IsReadReceipt(h[HeaderId.ContentType]) && (LooksLikeBounce(h)
                || (h[HeaderId.ContentType] ?? "").Contains("multipart/report", StringComparison.OrdinalIgnoreCase));

        private static DateTime MailDate(HeaderList h)
        {
            if (MimeKit.Utils.DateUtils.TryParse(h[HeaderId.Date] ?? "", out DateTimeOffset d) && d.Year > 1990) return d.LocalDateTime;
            string received = h[HeaderId.Received] ?? "";
            int at = received.LastIndexOf(';');
            return at >= 0 && MimeKit.Utils.DateUtils.TryParse(received.Substring(at + 1).Trim(), out d) && d.Year > 1990 ? d.LocalDateTime : DateTime.Now;
        }

        public static RejectedMail Parse(MimeMessage message)
        {
            var texts = new List<string>();
            var html = new List<string>();
            var originals = new List<HeaderList>();     // headers of the mail that bounced
            var status = new List<HeaderList>();

            foreach (MimeEntity part in message.BodyParts)
            {
                switch (part)
                {
                    case MessageDeliveryStatus s: status.AddRange(s.StatusGroups); break;
                    case MessagePart m when m.Message != null: originals.Add(m.Message.Headers); break;
                    case TextPart t when t.ContentType.IsMimeType("text", "rfc822-headers"):
                        // MimeKit normally reads this as a MessagePart; as text the REFNO is still found
                        texts.Add(t.Text); break;
                    case TextPart t when t.IsHtml: html.Add(HtmlToText(t.Text)); break;
                    case TextPart t: texts.Add(t.Text); break;
                }
            }

            HeaderList h = message.Headers;
            var actions = status.Select(g => g["Action"]).Where(a => a != null).ToList();
            string subject = message.Subject ?? "";
            string text = string.Join("\n", texts).Trim();

            return new RejectedMail
            {
                DocSrNo = FindRefNo(new[] { subject }.Concat(originals.Select(o => o[HeaderId.Subject])).Concat(texts).Concat(html)),
                From = message.From.Mailboxes.FirstOrDefault()?.Address ?? h[HeaderId.From] ?? "",
                To = FirstAddress(status.Select(g => g["Final-Recipient"]).Concat(status.Select(g => g["Original-Recipient"]))
                        .Append(h["X-Failed-Recipients"]).Concat(originals.Select(o => o[HeaderId.To]))),
                Subject = subject,
                Message = text != "" ? text : string.Join("\n", html).Trim(),
                Date = MailDate(h),
                // a delivery report says it itself; "delayed" is not a rejection
                Bounce = actions.Count > 0
                    ? actions.Any(a => a.Trim().StartsWith("failed", StringComparison.OrdinalIgnoreCase))
                    : !IsReadReceipt(message.Body?.Headers[HeaderId.ContentType]) && !Delay.IsMatch(subject) && LooksLikeBounce(h)
            };
        }

        private static string FindRefNo(IEnumerable<string> texts)
        {
            foreach (string t in texts)
            {
                string no = RefNo.Match(t ?? "").Groups[1].Value.TrimStart('0');
                if (no != "") return no;
            }
            return "";
        }

        private static string FirstAddress(IEnumerable<string> values) =>
            values.Select(v => Address.Match(v ?? "").Value).FirstOrDefault(a => a != "") ?? "";

        private static string HtmlToText(string h)
        {
            h = Regex.Replace(h ?? "", @"<(style|script|head)\b.*?</\1>", " ", Rx | RegexOptions.Singleline);
            h = Regex.Replace(h, @"<(br|/p|/div|/tr)\b[^>]*>", "\n", Rx);
            h = WebUtility.HtmlDecode(Regex.Replace(h, "<[^>]+>", " ")).Replace(' ', ' ');
            return Regex.Replace(Regex.Replace(h, @"[ \t]+", " "), @"\s*\n\s*", "\n").Trim();
        }

        // ---------------------------------- output ----------------------------------

        public static string ToXml(MailboxResult r) =>
            new XElement("Fetch",
                new XElement("MailsRead", r.MailsRead), new XElement("NoRefNo", r.NoRefNo), new XElement("TooLarge", r.TooLarge),
                new XElement("Cursor", r.Cursor),
                r.Mails.Select(m => new XElement("Row",
                    new XElement("DocSrNo", m.DocSrNo), new XElement("From", Clean(m.From, 100)), new XElement("To", Clean(m.To, 100)),
                    new XElement("Subject", Clean(m.Subject, 500)),
                    new XElement("MailDate", m.Date.ToString("yyyyMMdd")), new XElement("MailTime", m.Date.ToString("HH':'mm':'ss")),
                    new XElement("Message", Clean(m.Message.Replace("\r\n", "\n"), 4000)))))
            .ToString(SaveOptions.DisableFormatting);

        private static string Cut(string v, int max) => v.Length <= max ? v : v.Substring(0, max);

        /// <summary>Mail text can hold characters XML does not allow.</summary>
        private static string Clean(string v, int max)
        {
            v = Cut(v ?? "", max);
            var sb = new StringBuilder(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                if (XmlConvert.IsXmlChar(v[i])) sb.Append(v[i]);
                else if (i + 1 < v.Length && XmlConvert.IsXmlSurrogatePair(v[i + 1], v[i])) sb.Append(v[i]).Append(v[++i]);
            }
            return sb.ToString();
        }

        private sealed class MailFetchException : Exception
        {
            public MailFetchException(string message) : base(message) { }
        }

        private static string Explain(Exception ex) => ex switch
        {
            MailFetchException => ex.Message,
            AuthenticationException => "The POP3 server refused the user name or password. Check Mail Settings.",
            SslHandshakeException => "A secure connection to the POP3 server could not be made. Check Security, the port and the server's certificate.",
            OperationCanceledException or TimeoutException => "The POP3 server took too long to answer. Try again.",
            SocketException => "The POP3 server could not be reached. Check the server name and port, and that the API server may connect to it.",
            NotSupportedException => "The POP3 server does not support STARTTLS. Choose SSL/TLS in Mail Settings.",
            ProtocolException or CommandException or System.IO.IOException => "The POP3 server ended the connection or gave an error: " + ex.Message,
            _ => "The mails could not be read. See the API log."
        };

        // ---------------------------------- passwords ----------------------------------

        // Kept encrypted with a key made from Jwt:Key, which only the API has. If Jwt:Key is changed the passwords must be entered again.
        private string PasswordKey() =>
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("RejectedMailSettings|" + _utility.Decrypt(_configuration["Jwt:Key"]))));

        public string EncryptPassword(string plain) => _utility.Encrypt(plain, PasswordKey());

        private string DecryptPassword(string stored)
        {
            try { return _utility.Decrypt(stored, PasswordKey()); }
            catch (Exception) { throw new MailFetchException("The saved POP3 password cannot be read. Enter it again in Mail Settings."); }
        }

        /// <summary>
        /// RejectedMailSettingsSave: the page sends EPop3Password / ESmtpPassword; the stored procedure gets
        /// Pop3Password / SmtpPassword, encrypted for storage. A password left blank is sent on as blank (= keep the saved one).
        /// </summary>
        public void PrepareSettings(XmlDocument xml, Func<string, string> decryptFromPage)
        {
            foreach (XmlNode data in xml.GetElementsByTagName("X_Data").Cast<XmlNode>().ToList())
            {
                foreach (string name in new[] { "Pop3Password", "SmtpPassword" })
                {
                    // only a value encrypted here may reach the table
                    foreach (XmlNode n in data.SelectNodes(".//" + name).Cast<XmlNode>().ToList()) n.ParentNode.RemoveChild(n);
                    foreach (XmlNode n in data.SelectNodes(".//E" + name).Cast<XmlNode>().ToList())
                    {
                        string sent = n.InnerText.Trim();
                        XmlElement stored = xml.CreateElement(name);
                        stored.InnerText = sent == "" ? "" : EncryptPassword(decryptFromPage(sent));
                        n.ParentNode.ReplaceChild(stored, n);
                    }
                }
            }
        }
    }
}
