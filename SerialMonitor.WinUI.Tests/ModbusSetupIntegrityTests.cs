using System.Globalization;
using System.Reflection;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ModbusSetupIntegrityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ModbusSetup-").FullName;
    private string FilePath => Path.Combine(_root, "setup.json");
    private ModbusDeviceLibrary Library => new(Path.Combine(_root, "products"),
        Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => Directory.Delete(_root, true);

    private static ModbusSetup CommandFile(ModbusCommandStep step) =>
        new("SerialMonitor.ModbusRTU.v2", false, new(), new()
        {
            Commands = [new() { Id = "set", Name = "Set", Steps = [step] }]
        }, null) { Products = [] };

    private static ModbusCommandStep Command(string value) => new()
    {
        UnitId = 10, Value = value,
        Item = new() { Address = 120, Access = ModbusItemAccess.ReadWrite, Scale = 0.1 }
    };

    [Theory]
    [InlineData("de-DE", "ko-KR", 234)]
    [InlineData("ko-KR", "de-DE", 99)]
    public async Task NumericAndNamedValuesMustNeverChangeWireWordsAcrossCultures(string from, string to, int expected)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new(from);
            var step = Command("23,4");
            step.Item.ValueNames = [new() { Value = 99, Name = "23,4" }];
            Assert.Equal(expected, Assert.Single(step.EncodeValues()));
            await ModbusSetupTransfer.WriteAsync(FilePath, CommandFile(step), Token);
            Assert.Equal("23,4", step.Value);
            CultureInfo.CurrentCulture = new(to);
            var restored = await ModbusSetupTransfer.ReadAsync(FilePath, Token);
            var received = Assert.Single(Assert.Single(restored.Commands!.Commands).Steps);
            Assert.Equal(expected, Assert.Single(received.EncodeValues()));
            Assert.Equal("23,4", Assert.Single(received.Item.ValueNames).Name);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public async Task CommandBitFieldsSurviveFileAndProfileSerialization()
    {
        var step = Command("2.5");
        step.Item.BitFields = [new() { Name = "Status", Offset = 4, Width = 2 }];
        var source = CommandFile(step);
        await ModbusSetupTransfer.WriteAsync(FilePath, source, Token);
        var file = await ModbusSetupTransfer.ReadAsync(FilePath, Token);
        var saved = JsonSerializer.Deserialize<ModbusCommandSettings>(JsonSerializer.Serialize(file.Commands))!;
        saved.Validate();
        var result = saved.Commands[0].Steps[0];
        Assert.Equal(25, Assert.Single(result.EncodeValues()));
        var field = Assert.Single(result.Item.BitFields!);
        Assert.Equal(("Status", 4, 2), (field.Name, field.Offset, field.Width));
    }

    [Fact]
    public async Task SimulatorAndMonitoringCanUseDifferentRevisionsOfTheSameProduct()
    {
        var library = Library;
        var old = await library.SaveAsync(Product("Valve", "20"), null, Token);
        var serial = DispatchProxy.Create<ISerialService, ModbusRtuMonitorServiceTests.TestSerial>();
        var sensor = new ModbusSensorViewModel(new(serial, (_, _) => { }), () => true, () => { }, library: library);
        await sensor.InitializeLibraryAsync();
        sensor.SelectedProduct = sensor.Products.Single(p => p.Id == old.Id);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library) { Sensor = sensor };
        var current = await library.SaveAsync(Product("Valve", "33"), old, Token);
        await protocol.LoadMonitorCatalogAsync();
        protocol.AssignMonitorProduct(10, current);
        var captures = await protocol.CaptureSetupProductsAsync(Token);
        Assert.Equal("33", captures.Single(p => p.UnitIds.Contains(10)).Product.Points[0].InitialValue);
        var simulator = captures.Single(p => p.Simulator is not null);
        Assert.Empty(simulator.UnitIds);
        Assert.Equal("20", simulator.Product.Points[0].InitialValue);
    }

    [Fact]
    public async Task UpdatingOneLinkDoesNotSilentlyRefreshAnUnselectedDevice()
    {
        var library = Library;
        var old = await library.SaveAsync(Product("Original", "10"), null, Token);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library);
        await protocol.LoadMonitorCatalogAsync();
        protocol.AssignMonitorProduct(1, old);
        await library.SaveAsync(Product("External edit", "88"), old, Token);
        await protocol.ImportSetupProductsAsync([Link(2, "New", "22")], () => { }, Token);
        Assert.Equal("Original", protocol.GetMonitorProductRows().Single(r => r.UnitId == 1).Name);
        var snapshot = await protocol.CaptureSetupProductsAsync(Token);
        Assert.Equal("10", snapshot.Single(p => p.UnitIds.Contains(1)).Product.Points[0].InitialValue);
    }

    [Fact]
    public async Task AParenthesizedProductNameIsNotAnImportedNumberedCopy()
    {
        var library = Library;
        var other = await library.SaveAsync(Product("Valve (calibration)", "10"), null, Token);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library);
        await protocol.ImportSetupProductsAsync([Link(2, "Valve", "10")], () => { }, Token);
        Assert.NotEqual(other.Id, protocol.GetMonitorProducts()![2]);
        Assert.Equal("Valve", Assert.Single(protocol.GetMonitorProductRows()).Name);
    }

    [Fact]
    public async Task UncommittedImportsAreInvisibleToOtherWindowsEvenWhenTheFirstImportRollsBack()
    {
        var first = Library;
        var second = Library;
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, first);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var import = Task.Run(() => protocol.ImportSetupProductsAsync([Link(22, "Transient", "10")], () =>
        {
            entered.SetResult();
            release.Task.Wait(TimeSpan.FromSeconds(5), Token);
            throw new InvalidOperationException("Stale tab");
        }, Token), Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var observer = second.LoadAsync(Token);
        try { await Task.WhenAny(observer, Task.Delay(350, Token)); }
        finally { release.SetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => import);
        Assert.DoesNotContain((await observer).Items, item => item.Definition.Name == "Transient");
        Assert.Single((await second.LoadAsync(Token)).Items);
        Assert.Null(protocol.GetMonitorProducts());
    }

    [Fact]
    public async Task SimulatorInitialValueAndDecimalCommandCanBeReadOnAnotherLocale()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("de-DE");
            var command = Command("17,9");
            var product = System.Text.Json.Nodes.JsonNode.Parse(Product("Meter", "23,4"))!;
            product["points"]![0]!["scale"] = 0.1;
            var item = new ModbusSetupProduct([22], JsonSerializer.SerializeToElement(product))
                { Simulator = new(ModbusResponseTestMode.Delay, 250) };
            var setup = CommandFile(command) with { Format = "SerialMonitor.ModbusRTU.v3", Products = [item] };
            await ModbusSetupTransfer.WriteAsync(FilePath, setup, Token);
            CultureInfo.CurrentCulture = new("ko-KR");
            var restored = await ModbusSetupTransfer.ReadAsync(FilePath, Token);
            Assert.Equal(179, Assert.Single(restored.Commands!.Commands[0].Steps[0].EncodeValues()));
            Assert.Equal(234, Assert.Single(new ModbusSensorEngine(restored.Products![0].Product)
                .GetSnapshot().Points[0].Words));
            Assert.Equal("23,4", item.Product.Points[0].InitialValue);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task OlderAmbiguousLabelsAreRejectedInsteadOfGuessingTheWireValue()
    {
        var step = Command("9.9");
        step.Item.ValueNames = [new() { Value = 99, Name = "23,4" }];
        await ModbusSetupTransfer.WriteAsync(FilePath, CommandFile(step), Token);
        var source = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(FilePath, Token))!;
        source["Commands"]!["Commands"]![0]!["Steps"]![0]!["Value"] = "23,4";
        await File.WriteAllTextAsync(FilePath, source.ToJsonString(), Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => ModbusSetupTransfer.ReadAsync(FilePath, Token));
    }

    [Fact]
    public async Task RejectLabelRecognizedAsANumberOnlyByTheReceivingPC()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("ko-KR");
            var step = Command("23:4");
            step.Item.ValueNames = [new() { Value = 99, Name = "23:4" }];
            Assert.Equal(99, Assert.Single(step.EncodeValues()));
            await ModbusSetupTransfer.WriteAsync(FilePath, CommandFile(step), Token);
            var receiver = new CultureInfo("ko-KR");
            receiver.NumberFormat.NumberDecimalSeparator = ":";
            CultureInfo.CurrentCulture = receiver;
            Assert.Equal(234, Assert.Single(step.EncodeValues()));
            await Assert.ThrowsAsync<InvalidDataException>(() => ModbusSetupTransfer.ReadAsync(FilePath, Token));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task ProductPublicationAndSimulatorSelectionCompleteBeforeReturningControlToTheUser()
    {
        var library = Library;
        var serial = DispatchProxy.Create<ISerialService, ModbusRtuMonitorServiceTests.TestSerial>();
        var sensor = new ModbusSensorViewModel(new(serial, (_, _) => { }), () => true, () => { }, library: library);
        await sensor.InitializeLibraryAsync();
        var original = sensor.SelectedProduct;
        await using var analyzer = new ProtocolAnalyzer();
        var applied = false;
        var protocol = new ProtocolViewModel(analyzer, new AfterImportLibrary(library, () =>
        {
            applied = sensor.SelectedProduct?.Definition.Name == "New";
            sensor.SelectedProduct = original;
        })) { Sensor = sensor };
        var entry = Link(7, "New", "30") with { Simulator = new(ModbusResponseTestMode.Delay, 120) };
        await protocol.ImportSetupProductsAsync([entry], () => { }, Token);
        Assert.True(applied);
        Assert.Same(original, sensor.SelectedProduct);
        Assert.Single(protocol.GetMonitorProducts()!);
    }

    private sealed class AfterImportLibrary(IModbusDeviceLibrary inner, Action onReturn) : IModbusDeviceLibrary
    {
        public Task<ModbusDeviceLibraryResult> LoadAsync(CancellationToken token) => inner.LoadAsync(token);
        public Task<ModbusDevicePreset> SaveAsync(string json, ModbusDevicePreset? previous, CancellationToken token) =>
            inner.SaveAsync(json, previous, token);
        public Task DeleteAsync(ModbusDevicePreset preset, CancellationToken token) => inner.DeleteAsync(preset, token);
        public async Task ImportAsync(IReadOnlyList<ModbusSensorDefinition> products,
            Func<IReadOnlyList<ModbusDevicePreset>, Action> apply, CancellationToken token)
        {
            await inner.ImportAsync(products, apply, token);
            onReturn();
        }
    }

    private static string Product(string name, string value) => JsonSerializer.Serialize(new ModbusSensorDefinition
    {
        SchemaVersion = 1, Name = name, UnitId = 1,
        Points = [new() { Area = 3, Address = 0, Name = "Value", InitialValue = value }]
    }, ModbusDeviceLibrary.JsonOptions);

    private static ModbusSetupProduct Link(int unit, string name, string value) =>
        new([unit], JsonSerializer.Deserialize<JsonElement>(Product(name, value)));
}
