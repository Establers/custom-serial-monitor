using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.UI.Xaml;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ModbusMonitorProductTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SerialMonitor-observed-" + Guid.NewGuid().ToString("N"));
    private ModbusDeviceLibrary Library => new(Path.Combine(_directory, "products"), Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));

    [Fact]
    public async Task ApplyExistingProductToAnotherIdAndShowOnlyMatchedWireValues()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, Library) { IsVisible = true, SelectedViewIndex = 1 };
        var product = Assert.Single((await model.LoadMonitorCatalogAsync()).Items);
        model.AssignMonitorProduct(9, product);
        model.AssignMonitorProduct(12, product);
        Directory.CreateDirectory(_directory);
        var profilePath = Path.Combine(_directory, "profile.json");
        var profiles = new ProfileService();
        var profile = profiles.CreateDefaultProfile();
        profile.ModbusMonitorProducts = model.GetMonitorProducts();
        await profiles.SaveAsync(profilePath, profile, default);
        model.RemoveMonitorProduct(9);
        model.RestoreMonitorProducts((await profiles.LoadAsync(profilePath, default)).ModbusMonitorProducts);

        var time = DateTimeOffset.UtcNow;
        Offer(analyzer, ModbusRtuRequestBuilder.Read(9, 4, 39, 3), time);
        Offer(analyzer, Response([9, 4, 6, 0x08, 0xCA, 0x1C, 0x84, 0x10, 0x9A]), time.AddMilliseconds(10));
        Offer(analyzer, Response([9, 4, 6, 0x08, 0xCA, 0x1C, 0x84, 0x10, 0x9A]), time.AddMilliseconds(20));
        await WaitForFrames(analyzer, 3);
        model.Refresh();
        model.SelectedFrame = model.Frames[1];
        Assert.Equal(product.Definition.Name, model.DeviceValuesHeading);
        Assert.Contains("39–41", model.DeviceValuesHint);
        Assert.Collection(model.DeviceValues, row => Assert.Equal(("온도 (정수)", "22.5 °C"), (row.Name, row.Value)),
            row => Assert.Equal(("온도 (화씨·정수)", "73 °F"), (row.Name, row.Value)),
            row => Assert.Equal(("상대 습도 (정수)", "42.5 %RH"), (row.Name, row.Value)));
        Assert.Equal("08CA", model.DeviceValues[0].Raw);
        Assert.False(model.ValueInterpreter.IsExpanded);
        Assert.Contains("08 CA", model.Details);
        model.SelectedFrame = model.Frames[2];
        Assert.Empty(model.DeviceValues);
        Assert.Null(model.CreateReadReview());
        Assert.Contains("Matching request unavailable", model.DeviceValuesHint);
        Assert.True(model.ValueInterpreter.IsExpanded);
        Assert.Contains("+0: 2250", model.ValueInterpreter.ValuesText);
        model.RemoveMonitorProduct(9);
        Assert.Equal(Visibility.Collapsed, model.DeviceValuesVisibility);
        Assert.Equal(12, Assert.Single(model.GetMonitorProductRows()).UnitId);
    }

    private async Task<string> CreateAgentFileAsync()
    {
        var guide = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_authoring.md"));
        var json = guide.Split("```json")[1].Split("```")[0];
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "agent.json");
        await File.WriteAllTextAsync(path, json);
        return path;
    }

    [Fact]
    public async Task AgentGuideExampleImportsAndReimportKeepsTheOriginalLink()
    {
        var path = await CreateAgentFileAsync();
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, Library) { SelectedViewIndex = 1 };
        var product = await model.ImportMonitorProductAsync(path);
        model.AssignMonitorProduct(1, product);
        var copy = await model.ImportMonitorProductAsync(path);
        Assert.Equal(product.Definition.Name + " (2)", copy.Definition.Name);
        Assert.Single(copy.Definition.ReadExamples!);
        Assert.Equal(product.Id, model.GetMonitorProducts()![1]);
        Select(model, 3, 1, 1, [0, 49]);
        Assert.Equal("b0 운전=1 · b4–6 모드=3", Assert.Single(model.DeviceValues).BitFields);
        var review = Assert.IsType<ModbusReadReview>(model.CreateReadReview());
        var example = Assert.Single(product.Definition.ReadExamples!);
        Assert.Same(example, review.BestExample());
        Assert.Equal("0031", Assert.Single(review.Compare(example).Rows).Received.Raw);
    }

    [Fact]
    public async Task InvalidFilesLeaveTheProductAndIdLinkIntact()
    {
        var path = await CreateAgentFileAsync();
        var json = await File.ReadAllTextAsync(path);
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, Library) { SelectedViewIndex = 1 };
        var product = await model.ImportMonitorProductAsync(path);
        model.AssignMonitorProduct(9, product);
        await File.WriteAllTextAsync(path, "설명 " + json);
        await Assert.ThrowsAnyAsync<JsonException>(() => model.ImportMonitorProductAsync(path));
        await File.WriteAllTextAsync(path, new string('가', 90000));
        await Assert.ThrowsAsync<IOException>(() => model.ImportMonitorProductAsync(path));
        await File.WriteAllTextAsync(path, json.Replace("1BD6", "1BD7"));
        await Assert.ThrowsAsync<ArgumentException>(() => model.ImportMonitorProductAsync(path));
        Assert.Equal(product.Json, Assert.Single((await Library.LoadAsync(default)).Items.Where(p => !p.IsBuiltIn)).Json);
        Assert.Equal(product.Id, model.GetMonitorProducts()![9]);
    }

    [Fact]
    public async Task AgentFileRequiresExplicitLinkAndComparesTheSameAddressesAcrossIds()
    {
        var path = await CreateAgentFileAsync();
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, Library) { IsVisible = true, SelectedViewIndex = 1 };
        await model.LoadMonitorCatalogAsync();
        var product = await model.ImportMonitorProductAsync(path);
        Assert.Null(model.GetMonitorProducts());
        model.AssignMonitorProduct(9, product);

        var time = DateTimeOffset.UtcNow;
        Offer(analyzer, ModbusRtuRequestBuilder.Read(9, 3, 1, 1), time);
        Offer(analyzer, Response([9, 3, 2, 0, 49]), time.AddMilliseconds(5));
        Offer(analyzer, ModbusRtuRequestBuilder.Read(9, 3, 0, 3), time.AddMilliseconds(10));
        Offer(analyzer, Response([9, 3, 6, 255, 231, 0, 32, 0, 9]), time.AddMilliseconds(15));
        await WaitForFrames(analyzer, 4);
        model.Refresh();
        model.SelectedFrame = model.Frames[3];
        var review = Assert.IsType<ModbusReadReview>(model.CreateReadReview());
        var (request, rows) = review.Compare(review.BestExample()!);
        Assert.Equal(1, request.UnitId);
        Assert.Equal(2, rows.Length);
        Assert.Equal(("25 °C", "-2.5 °C"), (rows[0].Example.Value, rows[0].Received.Value));
        Assert.Contains("b4–6 모드=3", rows[1].ExampleValue);
        Assert.Contains("b4–6 모드=2", rows[1].ReceivedValue);
        Assert.Equal(2, (await review.ChangesAsync(default)).Count);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review.ChangesAsync(cancelled.Token));
    }

    [Fact]
    public async Task SavedProductKeepsItsLinkAndBitFieldsWithoutTheOriginalSourceFile()
    {
        var id = Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "products"));
        var path = Path.Combine(folder.FullName, id + ".json");
        const string json = """
            {"schemaVersion":1,"name":"제품","unitId":1,"source":"map.csv","points":[
              {"area":3,"address":65534,"name":"상태","valueType":"Int32","scale":0.5,"unit":"V","initialValue":"0",
               "swapBytes":true,"swapWords":true,"bitFields":[
                 {"name":"운전","offset":0},{"name":"모드","offset":14,"width":4},{"name":"경보","offset":31}]}
            ]}
            """;
        await File.WriteAllTextAsync(path, json);
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, Library) { SelectedViewIndex = 1 };
        var saved = (await model.LoadMonitorCatalogAsync()).Items.Single(item => item.Id == id);
        Assert.Equal("map.csv", saved.Definition.Source);
        model.RestoreMonitorProducts(new Dictionary<int, string> { [1] = id });
        // Logical Int32 0xFFFD0001, with the middle field crossing the word boundary.
        Select(model, 3, 65534, 2, [1, 0, 0xFD, 0xFF]);
        var row = Assert.Single(model.DeviceValues);
        Assert.Equal(("65534–65535", "상태", "-98303.5 V", "0100 FDFF"), (row.Address, row.Name, row.Value, row.Raw));
        Assert.Equal("b0 운전=1 · b14–17 모드=4 · b31 경보=1", row.BitFields);
        Select(model, 3, 65535, 1, [0xFD, 0xFF]);
        Assert.Empty(Assert.Single(model.DeviceValues).BitFields);
        var review = Assert.IsType<ModbusReadReview>(model.CreateReadReview());
        Assert.Null(review.BestExample());
        Assert.Throws<ArgumentException>(() => review.Compare(new ModbusReadExample
        {
            RequestHex = Convert.ToHexString(ModbusRtuRequestBuilder.Read(1, 3, 65534, 2)),
            ResponseHex = Convert.ToHexString(Response([1, 3, 4, 1, 0, 0xFD, 0xFF]))
        }));

        var csv = Path.Combine(_directory, "map.csv");
        await File.WriteAllTextAsync(csv, "area,address,name\n3,0,온도");
        await Assert.ThrowsAnyAsync<JsonException>(() => model.ImportMonitorProductAsync(csv));
        Assert.Equal(saved.Id, model.GetMonitorProducts()![1]);
        Assert.Equal(json, Assert.Single((await Library.LoadAsync(default)).Items.Where(item => !item.IsBuiltIn)).Json);
    }

    [Fact]
    public async Task ImportedMapDecodesEveryValueTypeIncludingBothBitAreasAndPartialReads()
    {
        Directory.CreateDirectory(_directory);
        var importedPath = Path.Combine(_directory, "product-upload.txt");
        await File.WriteAllTextAsync(importedPath, """
            {"schemaVersion":1,"name":"Mixed values","unitId":1,"points":[
              {"name":"Relay","area":1,"address":0,"initialValue":"0"},
              {"name":"Contact","area":2,"address":0,"initialValue":"0"},
              {"name":"Signed","area":3,"address":0,"initialValue":"0","valueType":"Int16","scale":0.1,"unit":"V"},
              {"name":"Unsigned","area":3,"address":1,"initialValue":"0","swapBytes":true,"scale":0.25,"unit":"A"},
              {"name":"Counter","area":3,"address":2,"initialValue":"0","valueType":"UInt32","swapBytes":true,"swapWords":true},
              {"name":"Total","area":3,"address":4,"initialValue":"0","valueType":"Int32","swapWords":true,"scale":0.5,"unit":"Ah"},
              {"name":"Temperature","area":3,"address":6,"initialValue":"0","valueType":"Float32","swapWords":true,"unit":"°C"},
              {"name":"Input","area":4,"address":0,"initialValue":"0"}
            ]}
            """);
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, Library) { SelectedViewIndex = 1 };
        var product = await model.ImportMonitorProductAsync(importedPath);
        model.AssignMonitorProduct(1, product);
        Assert.Contains((await Library.LoadAsync(default)).Items, item => item.Id == product.Id);

        Select(model, 3, 0, 9, [0xFF, 0xE7, 0x34, 0x12, 0x78, 0x56, 0x34, 0x12, 0xFF, 0xEC, 0xFF, 0xFF, 0, 0, 0x41, 0xCC, 0, 7]);
        Assert.Equal(new[] { "-2.5 V", "1165 A", "305419896", "-10 Ah", "25.5 °C", "0x0007" }, model.DeviceValues.Select(row => row.Value));
        Assert.Equal(new[] { "0", "1", "2–3", "4–5", "6–7", "8" }, model.DeviceValues.Select(row => row.Address));
        Assert.Equal("Undefined address", model.DeviceValues[^1].Name);
        Select(model, 3, 3, 1, [0x34, 0x12]);
        var partial = Assert.Single(model.DeviceValues);
        Assert.Equal(("3", "Counter", "Partial value", "3412"), (partial.Address, partial.Name, partial.Value, partial.Raw));
        Select(model, 1, 0, 1, [1]);
        Assert.Equal(("Relay", "1"), (model.DeviceValues[0].Name, model.DeviceValues[0].Value));
        Select(model, 2, 0, 1, [0]);
        Assert.Equal(("Contact", "0"), (model.DeviceValues[0].Name, model.DeviceValues[0].Value));
        Select(model, 4, 0, 1, [0, 12]);
        Assert.Equal(("Input", "12"), (model.DeviceValues[0].Name, model.DeviceValues[0].Value));
    }

    [Fact]
    public void ReadWriteResponseChoosesTheHoldingExampleWithMostCompleteCommonItems()
    {
        var product = ModbusSensorDefinition.Parse("""
            {"schemaVersion":1,"name":"meter","unitId":1,"points":[
                {"name":"counter","valueType":"UInt32","area":3,"address":0,"initialValue":"0"},
                {"name":"status","area":3,"address":2,"initialValue":"0"}]}
            """);
        ModbusReadExample Pair(byte area, int address, byte[] data) => new()
        {
            RequestHex = Convert.ToHexString(ModbusRtuRequestBuilder.Read(1, area, address, data.Length / 2)),
            ResponseHex = Convert.ToHexString(Response([1, area, (byte)data.Length, .. data]))
        };
        var input = Pair(4, 0, [0, 1, 0, 2, 0, 3]);
        var partial = Pair(3, 1, [0, 2, 0, 3]);
        var full = Pair(3, 0, [0, 1, 0, 2, 0, 3]);
        product.ReadExamples = [input, partial, full];
        var range = new ModbusReadMatch(1, 3, 0, 3);
        var frame = new ModbusRtuFrame(2, 1, DateTimeOffset.UtcNow, ProtocolDirection.Rx,
            Response([1, 23, 6, 0, 1, 0, 2, 0, 4]), ModbusFrameKind.Response, ModbusCrcStatus.Valid) { ReadMatch = range };
        var review = new ModbusReadReview(frame, range, product, [frame]);
        Assert.Same(full, review.BestExample());
        Assert.Throws<ArgumentException>(() => review.Compare(input));
        Assert.Equal("status", Assert.Single(review.Compare(partial).Rows).Received.Name);
        Assert.Equal(2, review.Compare(full).Rows.Length);
    }

    [Fact]
    public void HistoryUsesOnlyMatchedCompletePointsInTheSelectedSegmentAndDatesTheFirstNewSample()
    {
        var product = ModbusSensorDefinition.Parse("""
            {"schemaVersion":1,"name":"test","unitId":1,"points":[
              {"name":"상태","area":3,"address":9,"initialValue":"0","valueType":"UInt32","swapBytes":true,"swapWords":true,
               "bitFields":[{"name":"모드","offset":16,"width":3}]}]}
            """);
        ModbusRtuFrame Frame(int id, byte mode, byte unit = 1, byte function = 3) =>
            new(id, 10, DateTimeOffset.UnixEpoch.AddSeconds(id), ProtocolDirection.Rx,
                Response([unit, function, 4, 0, 0, mode, 0]), ModbusFrameKind.Response, ModbusCrcStatus.Valid)
            { ReadMatch = new(id - 1, 3, 9, 2) };
        var changed = Frame(8, 3, function: 23);
        var selected = Frame(9, 3);
        IProtocolFrame[] frames =
        [
            Frame(1, 7) with { Session = 9 }, Frame(2, 6) with { CaptureSegment = 3 }, Frame(3, 1), Frame(4, 2, 2),
            Frame(5, 4) with { ReadMatch = null }, Frame(6, 5) with { ReadMatch = new(5, 3, 8, 2) },
            Frame(7, 6) with { CrcStatus = ModbusCrcStatus.Invalid }, changed, selected, Frame(10, 7)
        ];
        var history = ModbusBitHistory.Find(frames, selected, selected.ReadMatch!.Value, product, default);
        var change = Assert.Single(history);
        Assert.Equal((changed.Timestamp, 9, 1u, 3u), (change.Timestamp, change.Address, change.Before, change.After));
        Assert.Contains("b16–18 모드", change.Label);
    }

    [Fact]
    public void CoilHistoryIsBoundedAndNewestFirst()
    {
        var product = ModbusSensorDefinition.Parse("""
            {"schemaVersion":1,"name":"test","unitId":1,"points":[{"name":"펌프","area":1,"address":9,"initialValue":"0"}]}
            """);
        var frames = Enumerable.Range(1, 110).Select(i => new ModbusRtuFrame(i, 1, DateTimeOffset.UnixEpoch.AddSeconds(i),
            ProtocolDirection.Rx, Response([1, 1, 2, 0, (byte)((i % 2) << 1)]), ModbusFrameKind.Response, ModbusCrcStatus.Valid)
            { ReadMatch = new(i - 1, 1, 0, 10) }).ToArray();
        var history = ModbusBitHistory.Find(frames, frames[^1], frames[^1].ReadMatch!.Value, product, default);
        Assert.Equal(100, history.Count);
        Assert.Equal((frames[^1].Timestamp, "펌프", 0u), (history[0].Timestamp, history[0].Name, history[0].After));
        Assert.Equal(frames[10].Timestamp, history[^1].Timestamp);
    }

    private static void Select(ProtocolViewModel model, byte area, int address, int quantity, byte[] bytes)
    {
        var frame = new ModbusRtuFrame(2, 1, DateTimeOffset.UtcNow, ProtocolDirection.Rx, Response([1, area, (byte)bytes.Length, .. bytes]),
            ModbusFrameKind.Response, ModbusCrcStatus.Valid) { ReadMatch = new(1, area, address, quantity) };
        model.SelectedFrame = new(frame);
    }

    private static byte[] Response(byte[] body)
    {
        Array.Resize(ref body, body.Length + 2);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(^2), ModbusRtuCrc.Compute(body.AsSpan(..^2)));
        return body;
    }

    private static void Offer(ModbusRtuAnalyzer analyzer, byte[] bytes, DateTimeOffset time) =>
        Assert.True(analyzer.TryEnqueue(bytes, ProtocolDirection.Rx, 1, time));

    private static async Task WaitForFrames(ModbusRtuAnalyzer analyzer, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (analyzer.Snapshot(includeFrames: false).TotalFrames < count) await Task.Delay(5, timeout.Token);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
