using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using SignalTracker.Controllers;
using SignalTracker.Models;
using SignalTracker.Services;
using SignalTracker.Services.ZipImport;

internal static class NetworkLogRadioMetricsRegression
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type ManualRowType = typeof(ProcessCSVController).GetNestedType("NetworkLogModel", BindingFlags.NonPublic)!;
    private static readonly MethodInfo ManualSerialize = typeof(ProcessCSVController).GetMethod("BuildNetworkLogExtraJson", PrivateStatic)!;
    private static readonly MethodInfo ZipMap = typeof(ZipImportService).GetMethod("BuildHeaderMap", PrivateStatic)!;
    private static readonly MethodInfo ZipBuild = typeof(ZipImportService).GetMethod("BuildNetworkLog", PrivateStatic)!;
    private static readonly MethodInfo ApiNormalize = typeof(MapViewController).GetMethod("ApplyNetworkLogExtraJsonFallbacks", PrivateStatic)!;

    internal static async Task RunAsync(string? archivePath, bool database)
    {
        UnitChecks();
        var records = new List<(string Path, string Manual, tbl_network_log Zip)>();
        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var entry in archive.Entries.Where(entry => entry.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                && (entry.Name.StartsWith("NetworkLog_", StringComparison.OrdinalIgnoreCase)
                    || entry.Name.StartsWith("NetworkLogOffline_", StringComparison.OrdinalIgnoreCase))))
            {
                using var stream = entry.Open();
                using var text = new StreamReader(stream);
                using var csv = Reader(text);
                Check(csv.Read() && csv.ReadHeader(), "Actual file has a CSV header.");
                var map = (Dictionary<string, int>)ZipMap.Invoke(null, [csv.HeaderRecord!])!;
                while (csv.Read())
                {
                    var timestamp = csv.GetField("Timestamp");
                    if (!DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
                    var manualRow = csv.GetRecord(ManualRowType)!;
                    var fields = Captured(csv);
                    var manual = (string)ManualSerialize.Invoke(null, [manualRow, fields])!;
                    var manualEntity = new tbl_network_log { extra_json = manual };
                    NetworkLogRadioMetrics.ApplyTo(manualEntity, fields);
                    var zip = (tbl_network_log)ZipBuild.Invoke(null, [csv, map, 17, 23, time, 0f, 0f])!;
                    using var expected = JsonDocument.Parse(SnapshotJson(manualEntity));
                    using var actual = JsonDocument.Parse(SnapshotJson(zip));
                    using var stored = JsonDocument.Parse(zip.extra_json!);
                    Check(NetworkLogRadioMetrics.ColumnTypes.Keys.All(key => !stored.RootElement.TryGetProperty(key, out _)),
                        "Typed radio values belong in columns, not JSON root null placeholders.");
                    foreach (var property in expected.RootElement.EnumerateObject().Where(p => !IsMetadata(p.Name)))
                        Check(actual.RootElement.TryGetProperty(property.Name, out var value) && value.GetRawText() == property.Value.GetRawText(),
                            "Manual and ZIP imports preserve identical typed radio fields: " + property.Name);
                    var api = Normalize(zip);
                    foreach (var property in actual.RootElement.EnumerateObject().Where(p => !IsMetadata(p.Name)))
                    {
                        using var response = JsonDocument.Parse(JsonSerializer.Serialize(api));
                        Check(response.RootElement.GetProperty(property.Name).GetRawText() == property.Value.GetRawText(),
                            "API retains stored metric type/value: " + property.Name);
                    }
                    records.Add((entry.Name, manual, zip));
                }
            }
            Check(records.Count > 0, "Actual archive must contain usable network rows.");
            var summary = records.GroupBy(record => record.Path).Select(group => new
            {
                file = group.Key, rows = group.Count(),
                metrics = Counts(group.Select(record => SnapshotJson(record.Zip)))
            }).ToArray();
            Directory.CreateDirectory("artifacts/radio-metrics-check");
            File.WriteAllText("artifacts/radio-metrics-check/archive-results.json", JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Actual archive: {records.Count} valid CSV rows across {summary.Length} files; both import serializers and API normalization agree.");
            foreach (var metric in Counts(records.Select(record => SnapshotJson(record.Zip))))
                Console.WriteLine($"  {metric.Key}: {metric.Value} populated values");
        }
        if (database) await DatabaseChecks(records);
        Console.WriteLine("Radio metric regressions passed: DL/UL and LTE/NR separation, raw capture, null/zero handling, labels, units, validation, legacy API compatibility and import parity.");
    }

    private static void UnitChecks()
    {
        const string fixture = "Timestamp,CQI,UL CQI,NR DL CQI,NR UL CQI,DL MCS,UL MCS,NR DL MCS,NR UL MCS,DL BLER,UL BLER,NR DL BLER (%),NR UL BLER (%),NR DL BLER init (%),PUSCH Tx (dBm),PUCCH Tx (dBm),RI,UL Layers,LTE DL Rank,NR DL Rank,NR UL Layers,DL Modulation,UL Modulation,NR DL Modulation,NR UL Modulation,TA\n2026-12-01 22:27:44,0,12,13,14,0,9,20,21,0,0.25,1.6,2.5,3.0,-4 dBm,0,1,2,1,4,2,QAM 16,QPSK,QAM 64,256QAM,7\n";
        using var csv = Reader(new StringReader(fixture));
        Check(csv.Read() && csv.ReadHeader() && csv.Read(), "Fixture row loads.");
        var row = csv.GetRecord(ManualRowType)!;
        var manual = (string)ManualSerialize.Invoke(null, [row, Captured(csv)])!;
        var manualEntity = new tbl_network_log { extra_json = manual };
        NetworkLogRadioMetrics.ApplyTo(manualEntity, Captured(csv));
        var map = (Dictionary<string, int>)ZipMap.Invoke(null, [csv.HeaderRecord!])!;
        var zip = (tbl_network_log)ZipBuild.Invoke(null, [csv, map, 17, 23, DateTime.UtcNow, 0f, 0f])!;
        foreach (var stored in new[] { SnapshotJson(manualEntity), SnapshotJson(zip) })
        {
            using var json = JsonDocument.Parse(stored);
            var root = json.RootElement;
            foreach (var (key, number) in new (string, double)[]
            {
                ("dl_cqi",0),("ul_cqi",12),("nr_dl_cqi",13),("nr_ul_cqi",14),
                ("dl_mcs",0),("ul_mcs",9),("nr_dl_mcs",20),("nr_ul_mcs",21),
                ("dl_bler",0),("ul_bler",0.25),("nr_dl_bler",1.6),("nr_ul_bler",2.5),("nr_dl_bler_init",3),
                ("pusch_tx_dbm",-4),("pucch_tx_dbm",0),("dl_rank",1),("ul_rank",2),
                ("lte_dl_rank_max",1),("nr_dl_rank",4),("nr_ul_rank",2)
            }) Check(root.GetProperty(key).GetDouble() == number, "Typed metric: " + key);
            Check(root.GetProperty("dl_mod").GetString() == "16QAM" && root.GetProperty("ul_mod").GetString() == "QPSK"
                && root.GetProperty("nr_dl_mod").GetString() == "64QAM" && root.GetProperty("nr_ul_mod").GetString() == "256QAM", "Modulation is categorical and direction-specific.");
            Check(root.GetProperty("network_log_fields").GetProperty("DL Modulation").GetString() == "QAM 16", "Raw source is retained.");
            var api = Normalize(stored);
            using var response = JsonDocument.Parse(api.extra_json!);
            Check(response.RootElement.GetProperty("nr_dl_mod").GetString() == "64QAM"
                && !response.RootElement.TryGetProperty("NR DL Modulation", out _), "API uses one canonical modulation key.");
            Check(response.RootElement.GetProperty("pusch_tx").GetString() == "-4 dBm"
                && response.RootElement.GetProperty("pusch_tx_dbm").GetDouble() == -4, "Legacy power string remains compatible alongside typed dBm.");
        }
        Check(zip.ta == "7" && zip.cqi == 0 && zip.session_id == 17 && zip.company_id == 23, "Timing advance, zero CQI and authorized row scope remain separate.");
        foreach (var type in new[] { typeof(ProcessCSVController), typeof(ZipImportService) })
        {
            var neighbour = (tbl_network_log_neighbour)type.GetMethod("ToNeighbourLog", PrivateStatic)!.Invoke(null, [zip])!;
            Check(SnapshotJson(neighbour) == SnapshotJson(zip), "Neighbour conversion preserves dedicated columns for " + type.Name);
        }
        var direct = Normalize(new tbl_network_log { nr_dl_bler = 0, pucch_tx_dbm = -4, nr_dl_mod = "64QAM", extra_json = "{}" });
        foreach (var response in new[] { JsonSerializer.Serialize(direct), Newtonsoft.Json.JsonConvert.SerializeObject(direct) })
        {
            using var json = JsonDocument.Parse(response);
            Check(json.RootElement.GetProperty("nr_dl_bler").GetDouble() == 0
                && json.RootElement.GetProperty("pucch_tx_dbm").GetDouble() == -4
                && json.RootElement.GetProperty("nr_dl_mod").GetString() == "64QAM"
                && json.RootElement.GetProperty("ul_mcs").ValueKind == JsonValueKind.Null,
                "GetNetworkLog returns explicit top-level columns even without source JSON.");
        }
        var authoritative = Normalize(new tbl_network_log { nr_dl_bler = 0, extra_json = """{"nr_dl_bler":12}""" });
        Check(authoritative.nr_dl_bler == 0 && Convert.ToDouble(authoritative.extra_json_data["nr_dl_bler"]) == 0,
            "A real column, including zero, takes priority over historical JSON.");
        using (var context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseMySql("Server=localhost;Database=radio_test", new MySqlServerVersion(new Version(8,0,29))).Options))
        {
            foreach(var entity in new[]{typeof(tbl_network_log),typeof(tbl_network_log_neighbour)})
                foreach(var column in NetworkLogRadioMetrics.ColumnTypes)
                {
                    var property=context.Model.FindEntityType(entity)!.FindProperty(column.Key);
                    Check(property != null && property.IsNullable && property.GetColumnType()==column.Value,
                        "EF maps the dedicated nullable column: "+entity.Name+"."+column.Key);
                }
        }
        var empty = new Dictionary<string, object?>();
        NetworkLogRadioMetrics.WriteTo(empty, new Dictionary<string, string?>
        {
            ["DL CQI"]="",["UL CQI"]="2147483647",["DL MCS"]="NaN",["UL MCS"]="32",
            ["DL BLER"]="Medium",["UL BLER"]="101",["NR DL Rank"]="31.5",["UL Layers"]="0",
            ["DL Modulation"]="0",["UL Modulation"]="6",["PUSCH Tx (dBm)"]="Infinity",["PUCCH Tx (dBm)"]="N/A"
        });
        Check(empty.Count == 12 && empty.Values.All(value => value == null), "Blank, sentinel, non-finite, invalid and unknown enum values stay null.");
        var absent = new Dictionary<string, object?>();
        NetworkLogRadioMetrics.WriteTo(absent, new Dictionary<string, string?> { ["BLER"]="Medium",["NR DL Modulation"]="QPSK" });
        Check(!absent.ContainsKey("dl_bler") && !absent.ContainsKey("ul_bler") && !absent.ContainsKey("dl_mod"), "No guessed direction or RAT.");
        var noAdvance = fixture.Replace(",TA\n", "\n").Replace(",7\n", "\n");
        using var noTa = Reader(new StringReader(noAdvance));
        noTa.Read(); noTa.ReadHeader(); noTa.Read();
        var noTaMap = (Dictionary<string, int>)ZipMap.Invoke(null, [noTa.HeaderRecord!])!;
        var noTaLog = (tbl_network_log)ZipBuild.Invoke(null, [noTa, noTaMap, 17, 23, DateTime.UtcNow, 0f, 0f])!;
        Check(noTaLog.ta == null, "PUSCH power is not timing advance when TA is absent.");
        var legacy = Normalize("""{"network_log_fields":{"NR DL BLER (%)":"0","PUCCH Tx (dBm)":"-2","NR DL Modulation":"QAM 64","UL MCS":"0"}}""");
        using var legacyJson = JsonDocument.Parse(legacy.extra_json!);
        Check(legacyJson.RootElement.GetProperty("nr_dl_bler").GetDouble()==0
            && legacyJson.RootElement.GetProperty("pucch_tx_dbm").GetDouble()==-2
            && legacyJson.RootElement.GetProperty("nr_dl_mod").GetString()=="64QAM", "Historical captured data normalizes without re-upload.");
        var nullWins = Normalize("""{"nr_dl_mod":null,"network_log_fields":{"NR DL Modulation":"0"}}""");
        using var nullJson = JsonDocument.Parse(nullWins.extra_json!);
        Check(nullJson.RootElement.GetProperty("nr_dl_mod").ValueKind==JsonValueKind.Null, "Explicit validated null cannot become a raw zero label.");
    }

    private static CsvReader Reader(TextReader text) => new(text, new CsvConfiguration(CultureInfo.InvariantCulture)
    {
        BadDataFound=null, MissingFieldFound=null, HeaderValidated=null,
        PrepareHeaderForMatch=args => NormalizeName(args.Header)
    });
    private static string NormalizeName(string name) => Regex.Replace(name,"[^a-z0-9]","",RegexOptions.IgnoreCase).ToLowerInvariant();
    private static Dictionary<string,string?> Captured(CsvReader csv)
    {
        var allowed=NetworkLogDashboardFallback.CapturedHeaders.Select(NormalizeName).ToHashSet();
        return csv.HeaderRecord!.Select((header,index)=>(header,index)).Where(pair=>allowed.Contains(NormalizeName(pair.header)))
            .ToDictionary(pair=>pair.header.Trim(),pair=>csv.GetField(pair.index));
    }
    private static bool IsMetadata(string key) => key is "network_log_fields" or "altitude" or "phone_heading" or "image_name"
        or "unsent_data" or "sub_session_id" or "sub_session_details" or "cs" or "ps";
    private static MapViewController.NetworkLogCacheRow Normalize(string json)
    {
        var row=new MapViewController.NetworkLogCacheRow {extra_json=json};
        ApiNormalize.Invoke(null,[row]);return row;
    }
    private static MapViewController.NetworkLogCacheRow Normalize(tbl_network_log source)
    {
        var row=new MapViewController.NetworkLogCacheRow {extra_json=source.extra_json ?? ""};
        NetworkLogRadioMetrics.CopyTo(source,row);ApiNormalize.Invoke(null,[row]);return row;
    }
    private static string SnapshotJson(INetworkLogRadioFields row)
    {
        var extra=row is tbl_network_log main ? main.extra_json : row is tbl_network_log_neighbour neighbour ? neighbour.extra_json : null;
        var values=string.IsNullOrWhiteSpace(extra) ? new Dictionary<string,object?>()
            : JsonSerializer.Deserialize<Dictionary<string,object?>>(extra)!;
        foreach(var property in typeof(INetworkLogRadioFields).GetProperties()) values[property.Name]=property.GetValue(row);
        return JsonSerializer.Serialize(values);
    }
    private static Dictionary<string,int> Counts(IEnumerable<string> rows)
    {
        var counts=new SortedDictionary<string,int>();
        foreach(var row in rows)
        {
            using var json=JsonDocument.Parse(row);
            foreach(var property in json.RootElement.EnumerateObject().Where(p=>!IsMetadata(p.Name) && p.Value.ValueKind!=JsonValueKind.Null))
                counts[property.Name]=counts.GetValueOrDefault(property.Name)+1;
        }
        return counts.ToDictionary(pair=>pair.Key,pair=>pair.Value);
    }
    private static void Check(bool condition,string message) { if(!condition) throw new Exception("Radio metrics: "+message); }

    private static async Task DatabaseChecks(List<(string Path,string Manual,tbl_network_log Zip)> records)
    {
        Check(records.Count>0,"Database round-trip requires an actual archive.");
        var configuration=new ConfigurationBuilder().SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json",optional:true).AddJsonFile("appsettings.Development.json",optional:true)
            .AddJsonFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Microsoft/UserSecrets/SignalTracker.LocalDevelopment/secrets.json"),optional:true)
            .AddEnvironmentVariables().Build();
        foreach(var region in new[]{"IN","TW"})
        {
            var value=configuration.GetConnectionString(RfLogUploadStore.ConnectionStringName(region));
            if(string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException(region+" database is not configured.");
            var connectionString=new MySqlConnectionStringBuilder(value) {ConnectionTimeout=8,DefaultCommandTimeout=20,Pooling=false};
            await using var connection=new MySqlConnection(connectionString.ConnectionString);
            await connection.OpenAsync();
            var table="radio_metric_check_"+Guid.NewGuid().ToString("N");
            // Connection-local table only, matching the deployed storage column type. No live rows or migrations are touched.
            await using(var create=new MySqlCommand($"CREATE TEMPORARY TABLE `{table}` LIKE tbl_network_log",connection)) await create.ExecuteNonQueryAsync();
            var existingColumns=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using(var columns=new MySqlCommand($"SHOW COLUMNS FROM `{table}`",connection))
            {
                await using var reader=await columns.ExecuteReaderAsync();
                while(await reader.ReadAsync()) existingColumns.Add(reader.GetString(0));
            }
            var missing=NetworkLogRadioMetrics.ColumnTypes.Where(column=>!existingColumns.Contains(column.Key)).ToArray();
            if(missing.Length>0)
            {
                await using var alter=new MySqlCommand($"ALTER TABLE `{table}` "+string.Join(", ",missing.Select(column=>$"ADD COLUMN `{column.Key}` {column.Value} NULL")),connection);
                await alter.ExecuteNonQueryAsync();
            }
            await using(var verify=new MySqlCommand($"SHOW CREATE TABLE `{table}`",connection))
            {
                await using var reader=await verify.ExecuteReaderAsync();
                Check(await reader.ReadAsync() && reader.GetString(1).Contains("CREATE TEMPORARY TABLE",StringComparison.OrdinalIgnoreCase),"Writes must target a verified temporary table.");
            }
            await using var transaction=await connection.BeginTransactionAsync();
            var properties=NetworkLogRadioMetrics.ColumnTypes.Keys.Select(key=>typeof(INetworkLogRadioFields).GetProperty(key)!).ToArray();
            foreach(var batch in records.Chunk(50))
            {
                await using var insert=new MySqlCommand {Connection=connection,Transaction=transaction};
                var values=new List<string>();int index=0;
                foreach(var record in batch)
                {
                    values.Add($"(@session{index},@company{index},@time{index},@network{index},@band{index},@json{index},"+
                        string.Join(",",properties.Select((property,pi)=>$"@radio{index}_{pi}"))+")");
                    insert.Parameters.AddWithValue("@session"+index,record.Zip.session_id);
                    insert.Parameters.AddWithValue("@company"+index,record.Zip.company_id);
                    insert.Parameters.AddWithValue("@time"+index,record.Zip.timestamp);
                    insert.Parameters.AddWithValue("@network"+index,record.Zip.network);
                    insert.Parameters.AddWithValue("@band"+index,record.Zip.band);
                    insert.Parameters.AddWithValue("@json"+index,record.Zip.extra_json);
                    for(var pi=0;pi<properties.Length;pi++) insert.Parameters.AddWithValue($"@radio{index}_{pi}",properties[pi].GetValue(record.Zip) ?? DBNull.Value);
                    index++;
                }
                insert.CommandText=$"INSERT INTO `{table}` (session_id,company_id,timestamp,network,band,extra_json,"+NetworkLogRadioMetrics.SqlProjection()+") VALUES "+string.Join(',',values);
                await insert.ExecuteNonQueryAsync();
            }
            await using(var read=new MySqlCommand($"SELECT extra_json,"+NetworkLogRadioMetrics.SqlProjection()+$" FROM `{table}` ORDER BY id",connection,transaction))
            {
                await using var reader=await read.ExecuteReaderAsync();int i=0;
                var ordinals=NetworkLogRadioMetrics.ReaderOrdinals(reader);
                while(await reader.ReadAsync())
                {
                    Check(reader.GetString(0)==records[i].Zip.extra_json,"Original metadata/source must survive storage.");
                    var stored=new MapViewController.NetworkLogCacheRow();
                    NetworkLogRadioMetrics.ReadColumns(stored,reader,ordinals);
                    foreach(var property in properties)
                        Check(Equals(property.GetValue(stored),property.GetValue(records[i].Zip)),"Typed database column round-trip: "+property.Name);
                    i++;
                }
                Check(i==records.Count,"Every actual CSV row must survive the database round-trip.");
            }
            await transaction.RollbackAsync();
            Console.WriteLine($"{region}: {records.Count} actual archive rows persisted and read back in 33 dedicated columns in a temporary table; rolled back. No live session rows changed.");
        }
    }
}
