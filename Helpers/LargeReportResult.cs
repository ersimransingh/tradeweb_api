using System;
using System.Data;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Newtonsoft.Json;
using TradeWeb.API.Models;

namespace TradeWeb.API.Helpers
{
    /// <summary>
    /// Response for report results with a very large number of rows (e.g. Holding for all clients).
    /// Writes the same JSON as the normal response, but compact, without ever holding the whole
    /// text in one string, and gzip-compressed when the client accepts it.
    /// It stays an ObjectResult holding the model, so EncryptResponse and the batch endpoint
    /// keep working on it.
    /// </summary>
    public class LargeReportResult : ObjectResult
    {
        /// <summary>Total rows (all tables) from which a response is treated as large.</summary>
        public const int RowThreshold = 20000;

        // Output above this size is buffered in a temp file, deleted when the response ends.
        private const int MemoryBufferBytes = 32 * 1024 * 1024;

        public LargeReportResult(CrossNetCommonModel model) : base(model)
        {
            StatusCode = StatusCodes.Status200OK;
        }

        public static long CountRows(DataSet data) =>
            data == null ? 0 : data.Tables.Cast<DataTable>().Sum(t => (long)t.Rows.Count);

        public static bool IsLarge(DataSet data) => CountRows(data) >= RowThreshold;

        public override async Task ExecuteResultAsync(ActionContext context)
        {
            var request = context.HttpContext.Request;
            var response = context.HttpContext.Response;
            bool gzip = request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase);

            // Build the body before touching the response, so a failure is still a clean error.
            await using var buffer = new FileBufferingWriteStream(MemoryBufferBytes);
            if (gzip)
            {
                using var compressed = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true);
                WriteJson(compressed, Value);
            }
            else
            {
                WriteJson(buffer, Value);
            }

            response.StatusCode = StatusCode ?? StatusCodes.Status200OK;
            response.ContentType = "text/plain; charset=utf-8"; // same as Ok(string), which this replaces
            response.Headers.Append("Vary", "Accept-Encoding");
            if (gzip)
            {
                response.Headers.ContentEncoding = "gzip";
            }
            response.ContentLength = buffer.Length;
            await buffer.DrainBufferAsync(response.Body, context.HttpContext.RequestAborted);
        }

        private static void WriteJson(Stream stream, object value)
        {
            using var text = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true);
            using var json = new JsonTextWriter(text) { Formatting = Formatting.None, CloseOutput = false };
            JsonSerializer.CreateDefault().Serialize(json, value);
        }
    }
}
