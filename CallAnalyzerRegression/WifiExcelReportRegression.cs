using System.Collections;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using SignalTracker.Controllers;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

internal static class WifiExcelReportRegression
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type Controller = typeof(ExcelReportController);
    private const string WifiCsv = """
timestamp,lat,lon,x,y,WiFi RSSI,Link Speed,Channel,Band,DL THPT,UL THPT,ssid,bssid
2026-10-30 14:00:00,,,10,10,-51@#0000FF,20@#008000,40@#F23030,5 GHz@#1565C0,0@#FF0000,0.5@#FF0000,Test AP,aa:bb:cc:dd:ee:01
2026-10-30 14:00:01,,,20,20,-83@#FF0000,6@#FFA500,41@#F23030,2.4 GHz@#EF6C00,2@#FFFF00,5@#006400,Test AP,aa:bb:cc:dd:ee:02
2026-10-30 14:00:02,,,30,30,@,0@#000000,40@#F23030,5 GHz@#1565C0,0@#FF0000,0@#FF0000,Test AP,aa:bb:cc:dd:ee:01
not-a-date,,,40,40,-50,10,40,5 GHz,1,1,Test AP,
# COUNTS: Tapped 12, Interp 780, Total rows 815
""";
    private const string Settings = """
Metric,Display Name,Type,Min,Max,Value,Color,Label
WIFI_RSSI,WiFi RSSI,RANGE,-50,0,,#FF23A854,Strong
WIFI_RSSI,WiFi RSSI,RANGE,-60,-50,,#FF0000FF,Good
WIFI_RSSI,WiFi RSSI,RANGE,-95,-60,,#FFFF0000,Weak
WIFI_LINK,Link Speed,RANGE,20,10000,,#FF008000,Good
WIFI_LINK,Link Speed,RANGE,0,20,,#FFFFA500,Low
WIFI_CHANNEL,Channel,VALUE,,,11,#FFEF6C00,ch 11
WIFI_BAND,Band,VALUE,,,2,#FFEF6C00,2.4 GHz
WIFI_BAND,Band,VALUE,,,5,#FF1565C0,5 GHz
DL_THPT,DL,RANGE,0,1,,#FFFF0000,Low
DL_THPT,DL,RANGE,1,1000,,#FF006400,Good
UL_THPT,UL,RANGE,0,1,,#FFFF0000,Low
UL_THPT,UL,RANGE,1,1000,,#FF006400,Good
""";

    private static object Call(string name, params object?[] args)
    {
        try { return Controller.GetMethod(name, Private)!.Invoke(null, args)!; }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
    private static object? Get(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Wi-Fi Excel: " + message);
    }
    private static MemoryStream Fixture(bool wifi, bool renamed = false, bool missingPlot = false, bool unknownBand = false)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            void Text(string name, string text) { using var writer = new StreamWriter(zip.CreateEntry("nested/" + name).Open()); writer.Write(text); }
            Text("session_params.txt", "capture_type=" + (wifi ? "WIFI" : "CELLULAR"));
            Text("ColorSettings_999.csv", Settings);
            if (wifi && !missingPlot) Text(renamed ? "image_plot.csv" : "WiFi_plot.csv", WifiCsv + (unknownBand
                ? "\n2026-10-30 14:00:03,,,40,40,-60,10,40,@,1,1,Test AP,aa:bb:cc:dd:ee:03\n" : ""));
            if (!wifi || missingPlot)
                Text("image_plot.csv", "timestamp,x,y,RSRP,RSRQ,SINR,DL THPT,UL THPT,EARFCN,Band,PCI\n2026-10-30 14:00:00,10,10,-80@#006400,-12@#006400,15@#006400,5@#006400,3@#006400,1300,B3,10");
            // A Wi-Fi archive can also contain cellular diagnostics; they must not win detection.
            Text("NetworkLog_20261030_140000.csv", "Timestamp,Network Type\n2026-10-30 14:00:00,4G");
            foreach (var metric in wifi ? new[] { "BAND", "WIFI_RSSI", "LINK_SPEED", "CHANNEL", "DL_THPT", "UL_THPT" }
                         : new[] { "BAND", "RSRP", "RSRQ", "SINR", "DL_THPT", "UL_THPT" })
            {
                using var image = new Image<Rgba32>(96, 64, new Rgba32(240, 240, 240));
                using var output = zip.CreateEntry($"nested/999_{metric}.png").Open();
                image.SaveAsPng(output);
            }
        }
        stream.Position = 0;
        return stream;
    }

    internal static async Task RunAsync(string[] realZips)
    {
        foreach (var renamed in new[] { false, true })
        {
            using var file = Fixture(true, renamed);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, true);
            var rows = (IList)Call("ExtractNetworkRowsFromZip", zip, 999L, true);
            Check(rows.Count == 3, "Skip invalid timestamps and footer rows, rather than fabricating readings.");
            Check(rows.Cast<object>().All(r => (bool)Get(r, "IsWifi")!), "Wi-Fi plot takes precedence over cellular diagnostics.");
            Check(Get(rows[0]!, "Rsrp") == null && (float)Get(rows[0]!, "WifiRssi")! == -51,
                "Wi-Fi RSSI never becomes cellular RSRP.");
            foreach (var earfcnWise in new[] { true, false })
            {
                var clean = (IList)Call("CleanZipRows", rows, earfcnWise);
                Check(clean.Cast<object>().Any(r => (string)Get(r, "BandSheetName")! == "2.4 GHz"), "GHz labels survive both sheet modes.");
            }
            var thresholds = Call("ExtractThresholdConfigFromZip", zip);
            foreach (var metric in new[] { "BAND", "WIFI_RSSI", "LINK_SPEED", "CHANNEL", "DL_THPT", "UL_THPT" })
            {
                var stats = ((IEnumerable)Call("CalculateLegendStatistics", rows, metric, thresholds, true)).Cast<object>().ToList();
                Check(stats.Sum(r => (int)Get(r, "Count")!) == 3, "Every row is accounted for in " + metric);
                if (metric == "CHANNEL") Check(stats.Count == 3, "Different out-of-range values sharing a color remain individual.");
                if (metric == "BAND") Check(stats.Count == 2, "Configured band value 2 matches 2.4 GHz.");
                if (metric == "WIFI_RSSI") Check(stats.Any(r => (string?)Get(Get(r, "Range")!, "ValueMatch") == "No Data"), "Missing RSSI stays missing.");
                if (metric == "DL_THPT") Check((int)Get(stats[0], "Count")! == 2, "Zero throughput is valid data.");
            }
        }
        using (var file = Fixture(true, missingPlot: true))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
        {
            try { Call("ExtractNetworkRowsFromZip", zip, 999L, true); throw new Exception("Missing Wi-Fi plot silently fell back to cellular."); }
            catch (InvalidDataException) { }
        }
        var rowType = Controller.GetNestedType("WalkTestLogRow", BindingFlags.NonPublic)!;
        var savedRows = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType))!;
        foreach (var network in new[] { "WiFi", "4G" })
        {
            var row = Activator.CreateInstance(rowType)!;
            rowType.GetProperty("Network")!.SetValue(row, network);
            rowType.GetProperty("WifiPrimaryCellInfo")!.SetValue(row, "SSID: \"Test\", BSSID: aa:bb:cc:dd:ee:ff, level: -50, linkSpeed: 100, band: \"5 GHz\", channel: 40, x: 10, y: 20");
            Call("PopulateWifiReportFields", row);
            rowType.GetProperty("SessionId")!.SetValue(row, 1);
            savedRows.Add(row);
            Check((bool)Get(row, "IsWifi")! == (network == "WiFi"), "Neighbor Wi-Fi scans do not reclassify cellular rows.");
            if (network == "WiFi") Check((float)Get(row, "WifiLinkSpeed")! == 100 && (string)Get(row, "BandSheetName")! == "5 GHz", "Saved Wi-Fi rows populate Wi-Fi fields.");
        }
        var otherSession = Activator.CreateInstance(rowType)!;
        rowType.GetProperty("SessionId")!.SetValue(otherSession, 2);
        savedRows.Add(otherSession);
        var unknownWifi = Activator.CreateInstance(rowType)!;
        rowType.GetProperty("IsWifi")!.SetValue(unknownWifi, true);
        rowType.GetProperty("SessionId")!.SetValue(unknownWifi, 3);
        savedRows.Add(unknownWifi);
        var selectedRows = (IList)Call("SelectReportCaptureRows", savedRows);
        Check(selectedRows.Count == 2 && selectedRows.Contains(otherSession), "Wi-Fi sessions exclude unknown bands and companion cellular diagnostics but retain other cellular sessions.");
        using (var wifi = Fixture(true, unknownBand: true)) using (var cellular = Fixture(false))
        {
            await Generate(new[] { ("wifi.zip", (Stream)wifi) }, "wifi", "separate", true);
            await Generate(new[] { ("cellular.zip", (Stream)cellular) }, "cellular", "separate", true);
            wifi.Position = cellular.Position = 0;
            await Generate(new[] { ("wifi.zip", (Stream)wifi), ("cellular.zip", (Stream)cellular) }, "mixed", "combined", false);
        }
        foreach (var path in realZips)
        {
            using var file = File.OpenRead(path);
            await Generate(new[] { (Path.GetFileName(path), (Stream)file) }, Path.GetFileNameWithoutExtension(path), "separate", true);
        }
        Console.WriteLine("Wi-Fi Excel regressions passed: detection, cellular parity, stored rows, settings, missing/zero values, individual outliers, sheet modes and mixed captures.");
    }

    private static async Task Generate((string Name, Stream Data)[] uploads, string name, string mode, bool earfcnWise)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "multipart/form-data; boundary=regression";
        context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            { ["ReportMode"] = mode, ["EarfcnWise"] = earfcnWise.ToString(), ["FilterByImageName"] = "false" });
        var controller = new ExcelReportController(null!, null!, null!, null!, null!, null!) { ControllerContext = new ControllerContext { HttpContext = context } };
        var request = new ZipReportUploadRequest { LogZips = uploads.Select(u => (IFormFile)new FormFile(u.Data, 0, u.Data.Length, "LogZips", u.Name)).ToList() };
        var response = await controller.GenerateFromZip(request);
        Check(response is FileContentResult, "GenerateFromZip returns an XLSX: " + name);
        var bytes = ((FileContentResult)response).FileContents;
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var texts = string.Join("\n", zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/") && e.Name.EndsWith(".xml"))
            .Select(e => { using var stream = e.Open(); return XDocument.Load(stream).ToString(); }));
        var imageCount = zip.Entries.Count(e => e.FullName.StartsWith("xl/media/"));
        Check(!texts.Contains("Wi-Fi (Unknown Band)", StringComparison.OrdinalIgnoreCase), "Unknown Wi-Fi bands are excluded from the report: " + name);
        Check(imageCount >= 6, "All six map metrics render: " + name);
        if (name == "cellular") Check(texts.Contains("RSRP Plot") && !texts.Contains("WIFI_RSSI Plot"), "Cellular output keeps original metrics.");
        else Check(texts.Contains("WIFI_RSSI Plot") && texts.Contains("LINK_SPEED Plot") && texts.Contains("CHANNEL Plot"), "Wi-Fi plots render automatically.");
        if (name == "mixed") Check(texts.Contains("RSRP Plot"), "Mixed capture retains cellular plots alongside Wi-Fi plots.");
        var directory = Path.Combine("artifacts", "wifi-excel-regression");
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, name + ".xlsx"), bytes);
        Console.WriteLine($"{name}: {imageCount} images, {bytes.Length:N0} bytes");
    }
}
