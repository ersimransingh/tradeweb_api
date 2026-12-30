using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using TradeWeb.API.QuestPdfTemplates;

namespace TradeWeb.API.QuestPdfServicesClass
{
    /// <summary>
    /// A PDF request that carries both the layout and the data, so no SQL is read from the JSON.
    /// Layout: document, companyheader, tablecolumns, globalfooter (same as the stored definitions).
    /// Data:   { "company": { }, "table1": { }, "table2": [ { }, ... ], ... }
    ///         table1 is the master record; the other keys match the names in tablecolumns.
    /// Any "tablesection" is ignored apart from its rendermode: datasource and updatequery are never used.
    /// </summary>
    public class DirectPdfPayload
    {
        private const string MasterKey = "table1";
        private const string CompanyKey = "company";

        public LayoutDefinition Layout { get; private set; }
        public DataRow MasterRow { get; private set; }
        public DataSet Details { get; private set; }
        public string CompanyCode { get; private set; }

        /// <exception cref="ArgumentException">The payload is incomplete or not allowed.</exception>
        public static DirectPdfPayload Parse(string json)
        {
            JObject root = ReadJson(json);

            Require<JObject>(root, "document");
            var tableColumns = Require<JObject>(root, "tablecolumns");
            var data = Require<JObject>(root, "data");
            root["companyheader"] ??= new JArray();
            root["globalfooter"] ??= new JArray();

            // Rebuilt from tablecolumns so that SQL sent by a caller can never reach the layout.
            root["tablesection"] = BuildSections(root["tablesection"] as JArray, tableColumns);

            LayoutDefinition layout = LayoutDefinition.FromJObject(root);
            if (!layout.Tables.ContainsKey(MasterKey))
                throw new ArgumentException($"tablecolumns.{MasterKey} is required.");

            foreach (var table in layout.Tables)
            {
                if (table.Value?.Columns == null || table.Value.Columns.Count == 0)
                    throw new ArgumentException($"tablecolumns.{table.Key}.columns is required.");

                table.Value.HeaderRows ??= new List<List<HeaderCell>>();

                // The template opens an image item's datafield as a path on the server.
                if (table.Value.Columns.Any(c => string.Equals(c.type, "image", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"tablecolumns.{table.Key}: image items are not supported.");
            }

            foreach (var key in data.Properties().Select(p => p.Name))
            {
                if (key != CompanyKey && !layout.Tables.ContainsKey(key))
                    throw new ArgumentException($"data.{key} has no matching entry in tablecolumns.");
            }

            var details = new DataSet();
            foreach (var table in layout.Tables)
                details.Tables.Add(BuildTable(table.Key, table.Value, data[table.Key], tableColumns[table.Key]));

            DataTable master = details.Tables[MasterKey];
            if (master.Rows.Count != 1)
                throw new ArgumentException($"data.{MasterKey} must contain exactly one record.");

            var company = data[CompanyKey] as JObject;
            foreach (var item in layout.Headers.Concat(layout.Footers))
            {
                if (item.datafield != null && company != null &&
                    company.TryGetValue(item.datafield, StringComparison.OrdinalIgnoreCase, out var value))
                    item.datafield = ToText(value, null, $"data.{CompanyKey}.{item.datafield}");
            }

            return new DirectPdfPayload
            {
                Layout = layout,
                MasterRow = master.Rows[0],
                Details = details,
                CompanyCode = company?.GetValue("CompanyCode", StringComparison.OrdinalIgnoreCase)?.ToString().Trim() ?? ""
            };
        }

        private static JObject ReadJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentException("Request body is empty.");

            // Keep dates as sent and keep the decimals of amounts (1000.50 must not become 1000.5).
            using var reader = new JsonTextReader(new StringReader(json))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal
            };
            try
            {
                return JObject.Load(reader);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid JSON: " + ex.Message);
            }
        }

        private static T Require<T>(JObject root, string name) where T : JToken =>
            root[name] as T ?? throw new ArgumentException($"{name} is required.");

        private static JArray BuildSections(JArray sent, JObject tableColumns)
        {
            var sections = new JArray();
            foreach (var key in tableColumns.Properties().Select(p => p.Name))
            {
                var match = sent?.OfType<JObject>().FirstOrDefault(s =>
                    string.Equals((string)s["tablemappingid"], key, StringComparison.OrdinalIgnoreCase));

                sections.Add(new JObject
                {
                    ["tablename"] = key == MasterKey ? "mastertable" : "transactiontable",
                    ["tablemappingid"] = key,
                    ["rendermode"] = (string)match?["rendermode"]
                });
            }
            return sections;
        }

        private static DataTable BuildTable(string name, TableDefinition definition, JToken rows, JToken columnsJson)
        {
            var records = rows switch
            {
                null => new List<JToken>(),
                { Type: JTokenType.Null } => new List<JToken>(),
                JObject single => new List<JToken> { single },
                JArray many => many.ToList(),
                _ => throw new ArgumentException($"data.{name} must be an object or an array of objects.")
            };

            var table = new DataTable(name);
            void AddColumn(string column)
            {
                if (!string.IsNullOrWhiteSpace(column) && !table.Columns.Contains(column))
                    table.Columns.Add(column, typeof(string));
            }

            // Grid totals read every configured column, so those must exist even when no row sends them.
            // The master is left alone: its layout also holds spacer and table items.
            if (name != MasterKey)
                foreach (var column in definition.Columns) AddColumn(column.datafield);

            // Optional "decimals" on a column replaces the CAST(... numeric(20,2)) of the SQL versions.
            var decimals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columnsJson["columns"].OfType<JObject>())
            {
                string field = (string)column["datafield"];
                int? places = (int?)column["decimals"];
                if (string.IsNullOrWhiteSpace(field) || places == null) continue;
                if (places < 0 || places > 10)
                    throw new ArgumentException($"tablecolumns.{name}.{field}: decimals must be between 0 and 10.");
                decimals[field] = places.Value;
            }

            for (int i = 0; i < records.Count; i++)
            {
                if (records[i] is not JObject record)
                    throw new ArgumentException($"data.{name}[{i}] must be an object.");

                foreach (var property in record.Properties()) AddColumn(property.Name);

                DataRow row = table.NewRow();
                foreach (var property in record.Properties().Where(p => !string.IsNullOrWhiteSpace(p.Name)))
                {
                    int? places = decimals.TryGetValue(property.Name, out var d) ? d : null;
                    row[property.Name] = ToText(property.Value, places, $"data.{name}[{i}].{property.Name}");
                }
                table.Rows.Add(row);
            }
            return table;
        }

        private static string ToText(JToken value, int? decimals, string path)
        {
            if (value is not JValue scalar)
                throw new ArgumentException($"{path} must be a single value.");

            string text = Convert.ToString(scalar.Value, CultureInfo.InvariantCulture) ?? "";

            return decimals != null && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                ? number.ToString("F" + decimals, CultureInfo.InvariantCulture)
                : text;
        }
    }
}
