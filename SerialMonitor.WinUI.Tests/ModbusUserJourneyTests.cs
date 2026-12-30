using System.Globalization;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

// Cross the authoring, monitor and actual profile persistence boundaries. The
// recording service checks explicit execution admission, without opening a port
// or pretending that an offline test has verified a physical device response.
public sealed class ModbusUserJourneyTests
{
    private sealed class SetupHost(ProtocolViewModel protocol) : IModbusSetupHost
    {
        public ProtocolViewModel Protocol => protocol;
        public ModbusLineSettings Line { get; private set; } = new(9600, 8, SerialParityMode.Even, SerialStopBitsMode.One);
        public bool CanImport => true;
        public string SelectedActualPortName { get; set; } = "COM11";
        public long SetupGeneration { get; set; } = 22;
        public bool IsConnected { get; set; }
        public string Message { get; private set; } = "";
        public void ShowSetupStatus(string text) => Message = text;
        public bool CanChangeLine { get; set; } = true;
        public void ApplyLine(ModbusLineSettings line) => Line = line;
    }

    [Theory]
    [InlineData("port")]
    [InlineData("generation")]
    [InlineData("connected")]
    public async Task ConnectionChangeDuringSetupPreviewRejectsTheStaleImport(string change)
    {
        using var journey = new Journey();
        await using var analyzer = new ProtocolAnalyzer();
        var host = new SetupHost(new ProtocolViewModel(analyzer));
        var model = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { }) { SetupHost = host };
        var setup = model.CreateSetupSnapshot() with { Line = null };
        setup.Reads.Groups[0].Settings.UnitId = 24;
        var revision = model.SetupRevision;
        if (change == "port") host.SelectedActualPortName = "COM12";
        if (change == "generation") host.SetupGeneration++;
        if (change == "connected") host.IsConnected = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.ApplySetupAsync(setup, revision, TestContext.Current.CancellationToken));
        Assert.Equal("1", model.UnitText);
        Assert.Equal(0, journey.Service.NonCommandCalls);
    }

    [Fact]
    public async Task ADisabledRoleMustNotPreventExportOfAnIndependentCommand()
    {
        using var journey = new Journey();
        var library = new ModbusDeviceLibrary(Path.Combine(Path.GetDirectoryName(journey.Path)!, "products"),
            Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
        var sensor = Simulator(library);
        await sensor.LoadExampleAsync();
        sensor.TestDelayText = "";
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library) { Sensor = sensor };
        protocol.RestoreMonitorProducts(new Dictionary<int, string> { [15] = Guid.NewGuid().ToString("N") });
        var model = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { })
            { SetupHost = new SetupHost(protocol) };
        model.ApplyCommandSettings(Seed());
        model.AddressText = "70000";
        var setup = await model.CaptureSetupAsync(model.SetupRevision, TestContext.Current.CancellationToken);
        var choices = new ModbusSetupSelection(model, setup, false);
        foreach (var section in choices.Sections) section.Select(true);
        var selected = choices.SelectedSetup();
        Assert.Equal(2, selected.Commands!.Commands.Count);
        Assert.Empty(selected.Reads.Groups);
        Assert.Empty(selected.Products!);
        Assert.Equal("70000", model.AddressText);
        Assert.Equal("", sensor.TestDelayText);
    }

    [Fact]
    public async Task BadActiveReadDraftCannotLeakAnOldTargetOrHideOtherValidGroups()
    {
        using var journey = new Journey();
        var model = journey.Model;
        model.ApplyPollingSettings(new() { SelectedGroupId = "bad", Groups = [
            new() { Id = "bad", Name = "Temperature", Settings = new() { UnitId = 7, Address = 32, Quantity = 2 } },
            new() { Id = "good", Name = "Status", Enabled = false, Settings = new() { UnitId = 9, Address = 64 } }
        ] });
        model.QuantityText = "126";
        var preview = await model.CaptureSetupAsync(model.SetupRevision, TestContext.Current.CancellationToken);
        var choices = new ModbusSetupSelection(model, preview, false);
        var rows = Assert.Single(choices.Sections).Rows;
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => !row.Enabled && row.Detail.Contains("125"));
        foreach (var section in choices.Sections) section.Select(true);
        var selected = choices.SelectedSetup();
        Assert.Equal("good", Assert.Single(selected.Reads.Groups).Id);
        Assert.Equal("good", selected.Reads.SelectedGroupId);
        Assert.Equal("126", model.QuantityText);
        Assert.Equal("bad", model.SelectedPollingGroup!.Id);
        Assert.Equal(0, journey.Service.NonCommandCalls);
    }

    [Fact]
    public async Task MergedWorkspaceLimitsFailBeforeChangingAnyOtherSection()
    {
        using var journey = new Journey();
        var model = journey.Model;
        model.ApplyPollingSettings(new() { SelectedGroupId = "g1", Groups = Enumerable.Range(1, 32)
            .Select(i => new ModbusPollingGroup { Id = $"g{i}", Settings = new() { UnitId = i } }).ToList() });
        var file = model.CreateSetupSnapshot() with
        {
            Reads = new() { SelectedGroupId = "other", Groups = [new() { Id = "other", Settings = new() { UnitId = 33 } }] },
            Commands = Seed()
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            model.ApplySetupAsync(file, model.SetupRevision, TestContext.Current.CancellationToken));
        Assert.Contains("32", error.Message);
        Assert.Equal(32, model.PollingGroups.Count);
        Assert.Equal("g1", model.SelectedPollingGroup!.Id);
        Assert.Empty(model.CommandChoices);
    }

    private static ModbusSensorViewModel Simulator(ModbusDeviceLibrary library)
    {
        var serial = System.Reflection.DispatchProxy.Create<ISerialService, ModbusRtuMonitorServiceTests.TestSerial>();
        return new(new(serial, (_, _) => { }), () => true, () => { }, library: library);
    }

    private const string SimulatorProduct = """
        {"schemaVersion":1,"name":"Valve rig","unitId":29,"responseDelayMs":37,"points":[
          {"name":"Setpoint","area":3,"address":100,"scale":0.1,"unit":"°C","initialValue":"23.4","writable":true},
          {"name":"Status","area":4,"address":201,"initialValue":"2","writable":false}
        ]}
        """;

    [Theory]
    [InlineData(0, "375")]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(3, "")]
    [InlineData(4, "")]
    public async Task SimulatorOnlyProductTravelsToANewLibraryWithoutStartingOrArming(int mode, string delay)
    {
        using var journey = new Journey();
        var token = TestContext.Current.CancellationToken;
        var root = Path.GetDirectoryName(journey.Path)!;
        var example = Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json");
        var from = new ModbusDeviceLibrary(Path.Combine(root, "sender"), example);
        var to = new ModbusDeviceLibrary(Path.Combine(root, "receiver"), example);
        await using var senderAnalyzer = new ProtocolAnalyzer();
        await using var receiverAnalyzer = new ProtocolAnalyzer();
        var source = Simulator(from);
        await source.InitializeLibraryAsync();
        await source.SaveProductAsync(SimulatorProduct);
        source.TestModeIndex = mode;
        if (mode == 0) source.TestDelayText = delay;
        var sender = new ProtocolViewModel(senderAnalyzer, from) { Sensor = source, SelectedViewIndex = 4 };
        var sendingTab = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { })
            { SetupHost = new SetupHost(sender) };
        var setup = await sendingTab.CaptureSetupAsync(sendingTab.SetupRevision, token);
        var export = new ModbusSetupSelection(sendingTab, setup, false);
        foreach (var section in export.Sections) section.Select(section.Key == "Simulator");
        Assert.Equal(1, export.Count);
        await ModbusSetupTransfer.WriteAsync(journey.Path, export.SelectedSetup(), token);
        var incoming = await ModbusSetupTransfer.ReadAsync(journey.Path, token);
        Assert.Empty(Assert.Single(incoming.Products!).UnitIds);
        var target = Simulator(to);
        await target.InitializeLibraryAsync();
        var receiver = new ProtocolViewModel(receiverAnalyzer, to) { Sensor = target, SelectedViewIndex = 1 };
        var receivingTab = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { })
            { SetupHost = new SetupHost(receiver) };
        receivingTab.UnitText = "17";
        var selection = new ModbusSetupSelection(receivingTab, incoming, true);
        Assert.Single((await to.LoadAsync(token)).Items);
        Assert.True(target.SelectedProduct!.IsBuiltIn);
        await receivingTab.ApplySetupAsync(selection.SelectedSetup(), receivingTab.SetupRevision, token);
        Assert.Equal("Valve rig", target.SelectedProduct!.Definition.Name);
        Assert.NotEqual(source.SelectedProduct!.Id, target.SelectedProduct.Id);
        Assert.Equal(target.SelectedProduct.Id, target.ProfileProductId);
        Assert.Equal(29, target.SelectedProduct.Definition.UnitId);
        Assert.Equal(37, target.SelectedProduct.Definition.ResponseDelayMs);
        Assert.Equal("23.4 °C", target.Points[0].CurrentValue);
        Assert.True(target.SelectedProduct.Definition.Points[0].Writable);
        Assert.False(target.SelectedProduct.Definition.Points[1].Writable);
        Assert.Equal(mode, target.TestModeIndex);
        Assert.Equal(delay, target.TestDelayText);
        Assert.Null(target.LiveSession);
        Assert.False(target.IsBusy);
        Assert.False(target.CanCancelTest);
        Assert.Equal(1, receiver.SelectedViewIndex);
        Assert.Null(receiver.GetMonitorProducts());
        Assert.Equal("17", receivingTab.UnitText);
        Assert.Equal(0, journey.Service.NonCommandCalls);
        Assert.Empty(journey.Service.Commands);
    }

    [Fact]
    public async Task ChangingTheSimulatorDoesNotChangeTheSharedProductUnlessExportingNewInitialValues()
    {
        using var journey = new Journey();
        var token = TestContext.Current.CancellationToken;
        var library = new ModbusDeviceLibrary(Path.Combine(Path.GetDirectoryName(journey.Path)!, "products"),
            Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
        var sensor = Simulator(library);
        await sensor.InitializeLibraryAsync();
        await sensor.SaveProductAsync(SimulatorProduct);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library) { Sensor = sensor, SelectedViewIndex = 4 };
        await protocol.LoadMonitorCatalogAsync();
        protocol.AssignMonitorProduct(12, sensor.SelectedProduct!);
        var tab = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { })
            { SetupHost = new SetupHost(protocol) };
        var run = sensor.StartAsync();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (sensor.LiveSession?.IsRunning != true) await Task.Delay(5, deadline.Token);
            sensor.Refresh();
            await sensor.ChangeValueAsync(sensor.LiveSession, sensor.Points[0], "35.5");
            sensor.ArmResponseTest();
            Assert.True(sensor.CanCancelTest);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tab.CaptureSetupAsync(tab.SetupRevision, token));
        }
        finally { await sensor.StopAsync(); await run; }
        var setup = await tab.CaptureSetupAsync(tab.SetupRevision, token);
        var export = new ModbusSetupSelection(tab, setup, false);
        Assert.True(export.CanUseLastValues);
        Assert.Equal("23.4", Assert.Single(export.SelectedSetup().Products!).Product.Points[0].InitialValue);
        var withChanges = export.SelectedSetup(useLastValues: true);
        await ModbusSetupTransfer.WriteAsync(journey.Path, withChanges, token);
        var restored = await ModbusSetupTransfer.ReadAsync(journey.Path, token);
        var simulation = restored.Products!.Single(p => p.Simulator is not null);
        Assert.Empty(simulation.UnitIds);
        Assert.Equal("35.5", simulation.Product.Points[0].InitialValue);
        Assert.Equal("2", simulation.Product.Points[1].InitialValue);
        var linked = restored.Products!.Single(p => p.Simulator is null);
        Assert.Equal(12, Assert.Single(linked.UnitIds));
        Assert.Equal("23.4", linked.Product.Points[0].InitialValue);
        Assert.Equal("23.4", sensor.SelectedProduct!.Definition.Points[0].InitialValue);
        Assert.Equal("35.5 °C", sensor.Points[0].CurrentValue);
        Assert.DoesNotContain("ArmedAt", await File.ReadAllTextAsync(journey.Path, token));
        await tab.ApplySetupAsync(restored, tab.SetupRevision, token);
        Assert.Equal("35.5 °C", sensor.Points[0].CurrentValue);
        Assert.Null(sensor.LiveSession);
        Assert.False(sensor.CanCancelTest);
        Assert.False(sensor.IsBusy);
        Assert.Equal("초기값", sensor.ValueColumnHeader);
    }

    [Fact]
    public async Task SwitchingToDirectTestKeepsTheSelectedExampleAndRejectsAmbiguousResponseTests()
    {
        using var journey = new Journey();
        var token = TestContext.Current.CancellationToken;
        var library = new ModbusDeviceLibrary(Path.Combine(Path.GetDirectoryName(journey.Path)!, "products"),
            Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
        var sensor = Simulator(library);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library) { Sensor = sensor, SelectedViewIndex = 4 };
        await sensor.LoadExampleAsync();
        protocol.SelectedViewIndex = 2;
        var tab = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { })
            { SetupHost = new SetupHost(protocol) };
        var draft = await tab.CaptureSetupAsync(tab.SetupRevision, token);
        var export = new ModbusSetupSelection(tab, draft, false);
        Assert.True(export.IncludesSimulator);
        await ModbusSetupTransfer.WriteAsync(journey.Path, export.SelectedSetup(), token);
        var json = await File.ReadAllTextAsync(journey.Path, token);
        foreach (var invalid in new[] { 0, 5001 })
        {
            var file = System.Text.Json.Nodes.JsonNode.Parse(json)!;
            file["Products"]![0]!["Simulator"]!["ExtraDelayMs"] = invalid;
            await File.WriteAllTextAsync(journey.Path, file.ToJsonString(), token);
            await Assert.ThrowsAsync<InvalidDataException>(() => ModbusSetupTransfer.ReadAsync(journey.Path, token));
        }
        var twice = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var products = twice["Products"]!.AsArray();
        products.Add(products[0]!.DeepClone());
        await File.WriteAllTextAsync(journey.Path, twice.ToJsonString(), token);
        await Assert.ThrowsAsync<InvalidDataException>(() => ModbusSetupTransfer.ReadAsync(journey.Path, token));
        Assert.Equal(2, protocol.SelectedViewIndex);
        Assert.Null(sensor.LiveSession);
    }

    [Fact]
    public async Task SharedDefinitionCanBeUsedForEitherRoleWithoutCouplingItsIdsOrChangingOtherSettings()
    {
        using var journey = new Journey();
        var token = TestContext.Current.CancellationToken;
        var library = new ModbusDeviceLibrary(Path.Combine(Path.GetDirectoryName(journey.Path)!, "products"),
            Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
        var saved = await library.SaveAsync(SimulatorProduct, null, token);
        var simulator = Simulator(library);
        simulator.InitialProductId = saved.Id; // Saved tab, simulator has not been opened yet.
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library) { Sensor = simulator, SelectedViewIndex = 2 };
        await protocol.LoadMonitorCatalogAsync();
        protocol.AssignMonitorProduct(7, saved);
        protocol.AssignMonitorProduct(12, saved);
        var tab = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { })
            { SetupHost = new SetupHost(protocol) };
        var setup = await tab.CaptureSetupAsync(tab.SetupRevision, token);
        var product = Assert.Single(setup.Products!);
        Assert.Equal(29, product.Product.UnitId);
        Assert.Equal(new[] { 7, 12 }, product.UnitIds);
        Assert.NotNull(product.Simulator);
        Assert.Null(simulator.SelectedProduct);
        var choices = new ModbusSetupSelection(tab, setup, false);
        Assert.True(choices.IncludesSimulator);
        choices.Sections.Single(s => s.Key == "Simulator").Select(false);
        var monitoring = choices.SelectedSetup();
        Assert.Equal("SerialMonitor.ModbusRTU.v2", monitoring.Format);
        Assert.Null(Assert.Single(monitoring.Products!).Simulator);
        await ModbusSetupTransfer.WriteAsync(journey.Path, monitoring, token);
        var oldFile = await ModbusSetupTransfer.ReadAsync(journey.Path, token);
        await simulator.InitializeLibraryAsync();
        simulator.SelectedProduct = simulator.Products.Single(p => p.IsBuiltIn);
        simulator.TestModeIndex = 4;
        await tab.ApplySetupAsync(oldFile, tab.SetupRevision, token);
        Assert.True(simulator.SelectedProduct!.IsBuiltIn);
        Assert.Equal(4, simulator.TestModeIndex);
        var revision = tab.SetupRevision;
        simulator.TestModeIndex = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => tab.ApplySetupAsync(setup, revision, token));
        Assert.True(simulator.SelectedProduct.IsBuiltIn);
        Assert.Equal(2, simulator.TestModeIndex);
        Assert.Equal(0, journey.Service.NonCommandCalls);
    }

    [Fact]
    public async Task PortableSetupCarriesOneProductForTwoIdsAndImportsOnlySelectedLinks()
    {
        using var journey = new Journey();
        var token = TestContext.Current.CancellationToken;
        var root = Path.GetDirectoryName(journey.Path)!;
        var example = Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json");
        var library = new ModbusDeviceLibrary(Path.Combine(root, "local"), example);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library) { SelectedViewIndex = 1 };
        var host = new SetupHost(protocol);
        var model = new ModbusRtuViewModel(journey.Service, () => true, () => Task.CompletedTask, () => { }) { SetupHost = host };
        var original = Assert.Single((await protocol.LoadMonitorCatalogAsync()).Items);
        protocol.AssignMonitorProduct(7, original);
        protocol.AssignMonitorProduct(12, original);
        model.ApplyCommandSettings(Seed());
        var outgoing = await model.CaptureSetupAsync(model.SetupRevision, token);
        await ModbusSetupTransfer.WriteAsync(journey.Path, outgoing, token);
        var incoming = await ModbusSetupTransfer.ReadAsync(journey.Path, token);
        var device = Assert.Single(incoming.Products!);
        Assert.Equal(new[] { 7, 12 }, device.UnitIds);
        Assert.Equal(247, device.Product.UnitId);
        Assert.Equal(12, device.Product.Points.Count);
        protocol.RemoveMonitorProduct(7);
        protocol.RemoveMonitorProduct(12);
        protocol.AssignMonitorProduct(24, original);
        model.UnitText = "42";
        model.WriteValuesText = "77";
        model.ApplyCommandSettings(new());
        host.ApplyLine(new(115200, 8, SerialParityMode.None, SerialStopBitsMode.One));
        host.CanChangeLine = false;
        var selection = new ModbusSetupSelection(model, incoming, true);
        Assert.False(selection.Sections.Single(s => s.Key == "Line").Enabled);
        Assert.Equal(0, selection.Sections.Single(s => s.Key == "Commands").Count);
        foreach (var section in selection.Sections) section.Select(false);
        Assert.Throws<InvalidOperationException>(() => selection.SelectedSetup());
        var products = selection.Sections.Single(s => s.Key == "Products");
        products.Rows.Single(r => r.Key == "7").Selected = true;
        var justOne = selection.SelectedSetup();
        Assert.Empty(justOne.Reads.Groups);
        Assert.Null(justOne.Line);
        Assert.Null(justOne.Commands);
        Assert.Equal(7, Assert.Single(Assert.Single(justOne.Products!).UnitIds));
        var revision = model.SetupRevision;
        protocol.AssignMonitorProduct(33, original);
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.ApplySetupAsync(justOne, revision, token));
        Assert.DoesNotContain(7, protocol.GetMonitorProducts()!.Keys);
        await model.ApplySetupAsync(justOne, model.SetupRevision, token);
        Assert.Equal(new[] { 7, 24, 33 }, protocol.GetMonitorProducts()!.Keys.Order());
        Assert.Single((await library.LoadAsync(token)).Items);
        Assert.Equal("42", model.UnitText);
        Assert.Equal("77", model.WriteValuesText);
        Assert.Empty(model.CommandChoices);
        Assert.Equal(115200, host.Line.BaudRate);
        Assert.Equal(1, protocol.SelectedViewIndex);
        Assert.NotEmpty(host.Message);
        Assert.Empty(journey.Service.Commands);
        Assert.Equal(0, journey.Service.NonCommandCalls);
    }

    [Fact]
    public async Task SelectingOneRangeAndOneCommandOmitsOtherDataAndRestoresCorrectTargets()
    {
        using var journey = new Journey();
        var model = journey.Model;
        model.ApplyPollingSettings(new() { SelectedGroupId = "a", Groups = [
            new() { Id = "a", Settings = new() { UnitId = 8 } },
            new() { Id = "b", Enabled = false, Settings = new() { UnitId = 23, Quantity = 5 } }] });
        model.ApplyCommandSettings(Seed());
        var source = model.CreateSetupSnapshot();
        var selection = new ModbusSetupSelection(model, source, importing: false);
        selection.Sections.Single(s => s.Key == "Reads").Rows[0].Selected = false;
        selection.Sections.Single(s => s.Key == "Commands").Rows[0].Selected = false;
        var token = TestContext.Current.CancellationToken;
        await ModbusSetupTransfer.WriteAsync(journey.Path, selection.SelectedSetup(), token);
        var selected = await ModbusSetupTransfer.ReadAsync(journey.Path, token);
        Assert.Equal(23, Assert.Single(selected.Reads.Groups).Settings.UnitId);
        Assert.Equal("b", selected.Reads.SelectedGroupId);
        Assert.False(selected.Reads.Groups[0].Enabled);
        Assert.Equal("stop", Assert.Single(selected.Commands!.Commands).Id);
        Assert.Null(selected.Commands.SelectedCommandId);
        Assert.Equal(2, source.Reads.Groups.Count);
        Assert.Equal(2, source.Commands!.Commands.Count);
    }

    [Fact]
    public async Task ProductNameCollisionAddsOneReusableCopyAndRejectedCommitCleansUp()
    {
        using var journey = new Journey();
        var token = TestContext.Current.CancellationToken;
        var example = Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json");
        var library = new ModbusDeviceLibrary(Path.Combine(Path.GetDirectoryName(journey.Path)!, "products"), example);
        await using var analyzer = new ProtocolAnalyzer();
        var protocol = new ProtocolViewModel(analyzer, library);
        var original = Assert.Single((await protocol.LoadMonitorCatalogAsync()).Items);
        protocol.AssignMonitorProduct(4, original);
        var updated = ModbusSensorDefinition.Parse(original.Json);
        updated.ResponseDelayMs = 42;
        var product = new ModbusSetupProduct([4, 11], JsonSerializer.SerializeToElement(updated, ModbusDeviceLibrary.JsonOptions));
        await Assert.ThrowsAsync<InvalidOperationException>(() => protocol.ImportSetupProductsAsync(
            [product], () => throw new InvalidOperationException(), token));
        Assert.Single((await library.LoadAsync(token)).Items);
        Assert.Equal("ee071", protocol.GetMonitorProducts()![4]);
        await protocol.ImportSetupProductsAsync([product], () => { }, token);
        var imported = protocol.GetMonitorProducts()![4];
        Assert.NotEqual("ee071", imported);
        Assert.Equal(imported, protocol.GetMonitorProducts()![11]);
        await protocol.ImportSetupProductsAsync([product], () => { }, token);
        var all = (await library.LoadAsync(token)).Items;
        Assert.Equal(2, all.Count);
        Assert.Equal(imported, protocol.GetMonitorProducts()![4]);
        Assert.Equal(42, all.Single(p => p.Id == imported).Definition.ResponseDelayMs);
        Assert.Equal(0, all.Single(p => p.IsBuiltIn).Definition.ResponseDelayMs);
    }

    [Fact]
    public async Task ImportingOneCommandFromLegacyFileLeavesReadSettingsAlone()
    {
        using var journey = new Journey();
        var model = journey.Model;
        var token = TestContext.Current.CancellationToken;
        model.ApplySettings(new() { UnitId = 2 });
        model.ApplyCommandSettings(Seed());
        var legacy = model.CreateSetupSnapshot() with { Format = "SerialMonitor.ModbusRTU.v1", Products = null };
        await ModbusSetupTransfer.WriteAsync(journey.Path, legacy, token);
        var incoming = await ModbusSetupTransfer.ReadAsync(journey.Path, token);
        Assert.Null(incoming.Products);
        model.ApplySettings(new() { UnitId = 20 });
        model.ApplyCommandSettings(new());
        var choices = new ModbusSetupSelection(model, incoming, true);
        choices.Sections.Single(s => s.Key == "Reads").Select(false);
        choices.Sections.Single(s => s.Key == "Commands").Rows[1].Selected = true;
        await model.ApplySetupAsync(choices.SelectedSetup(), model.SetupRevision, token);
        Assert.Equal("20", model.UnitText);
        Assert.Equal("stop", Assert.Single(model.CommandChoices).Id);
        Assert.Null(model.SelectedCommand);
        Assert.Empty(journey.Service.Commands);
    }

    [Fact]
    public async Task ImportUpdatesMatchingIdsAndKeepsOtherNamedGroupsAndCommands()
    {
        using var journey = new Journey();
        var model = journey.Model;
        model.ApplyPollingSettings(new() { SelectedGroupId = "a", Groups = [
            new() { Id = "a", Name = "Local", Settings = new() { UnitId = 10 } },
            new() { Id = "b", Name = "Old", Settings = new() { UnitId = 11 } }] });
        model.ApplyCommandSettings(Seed());
        var incoming = model.CreateSetupSnapshot();
        incoming.Reads.Groups.RemoveAt(0);
        incoming.Reads.SelectedGroupId = "b";
        incoming.Reads.Groups[0].Settings.UnitId = 15;
        incoming.Commands!.Commands.RemoveAt(0);
        incoming.Commands.SelectedCommandId = "stop";
        incoming.Commands.Commands[0].Steps[0].Value = "37";
        await model.ApplySetupAsync(incoming, model.SetupRevision, TestContext.Current.CancellationToken);
        await model.ApplySetupAsync(incoming, model.SetupRevision, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 10, 15 }, model.CreatePollingEditorSettings().Groups.Select(g => g.Settings.UnitId));
        Assert.Equal(new[] { "6", "37" }, model.CreateCommandEditorSettings().Commands.Select(c => c.Steps[0].Value));
        Assert.Equal("b", model.SelectedPollingGroup!.Id);
        Assert.Empty(journey.Service.Commands);
        Assert.Equal(0, journey.Service.NonCommandCalls);
    }

    [Fact]
    public async Task SetupFileRestoresEditedGroupsAndIndependentWritesWithoutSendingOrSaving()
    {
        using var sender = new Journey();
        sender.Model.ApplyPollingSettings(new()
        {
            SelectedGroupId = "temp",
            Groups = [
                new() { Id = "status", Enabled = false, Settings = new() { UnitId = 9, Function = 2 } },
                new() { Id = "temp", Name = "온도", Settings = new() { UnitId = 7, Address = 32, Quantity = 4,
                    Items = [new() { Name = "실내", Unit = "°C", Address = 32, Scale = 0.1, SwapBytes = true },
                        new() { Address = 33, ValueNames = [new() { Value = 1, Name = "운전" }] }] } }
            ]
        });
        sender.Model.IntervalText = "750";
        sender.Model.TimeoutText = "2500";
        sender.Model.SwapWords = true;
        sender.Model.ApplyCommandSettings(Seed());
        sender.Model.SelectedCommand = sender.Model.CommandChoices[1];
        sender.Model.WriteValuesText = "54321";
        var token = TestContext.Current.CancellationToken;
        var file = sender.Model.CreateSetupSnapshot();
        await ModbusSetupTransfer.WriteAsync(sender.Path, file, token);
        var json = await File.ReadAllTextAsync(sender.Path, token);
        Assert.DoesNotContain("54321", json);
        Assert.DoesNotContain("PortName", json);
        Assert.DoesNotContain("SaveDirectory", json);
        Assert.DoesNotContain("IsPolling", json);
        using var receiver = new Journey { Connected = true };
        receiver.Model.ApplySettings(new() { UnitId = 15 });
        receiver.Model.WriteValuesText = "12";
        var revision = receiver.Model.SetupRevision;
        var incoming = await ModbusSetupTransfer.ReadAsync(sender.Path, token);
        Assert.Equal("15", receiver.Model.UnitText);
        await receiver.Model.ApplySetupAsync(incoming, revision, token);
        incoming.Reads.Groups[1].Settings.Items.Clear();
        Assert.Empty(receiver.Model.WriteValuesText);
        Assert.Equal(0, receiver.Saves);
        Assert.Equal(0, receiver.Service.NonCommandCalls);
        Assert.Empty(receiver.Service.Commands);
        Assert.Empty(sender.Service.Commands);
        Assert.Equal(0, sender.Service.NonCommandCalls);
        receiver.Connected = false;
        await receiver.SaveAndReloadAsync();
        Assert.Equal("temp", receiver.Model.SelectedPollingGroup!.Id);
        Assert.Equal("온도", receiver.Model.SelectedPollingGroup.Name);
        Assert.Equal(1, receiver.Model.EnabledGroupCount);
        Assert.False(receiver.Model.PollingGroups[0].IsEnabled);
        var target = receiver.Model.CreateSettingsSnapshot();
        Assert.Equal((7, 32, 750, 2500), (target.UnitId, target.Address, target.IntervalMs, target.TimeoutMs));
        Assert.True(target.SwapWords);
        Assert.Equal(("실내", "°C", 0.1, true), (target.Items[0].Name, target.Items[0].Unit, target.Items[0].Scale, target.Items[0].SwapBytes));
        Assert.Equal("운전", Assert.Single(target.Items[1].ValueNames).Name);
        Assert.Equal("stop", receiver.Model.SelectedCommand!.Id);
        receiver.Connected = true;
        await receiver.Model.ExecuteSelectedCommandAsync();
        var step = Assert.Single(Assert.Single(receiver.Service.Commands).Steps);
        Assert.Equal((7, 520, "99"), (step.UnitId, step.Item.Address, step.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleRangeTransferPreservesLocalCommandsWhenEitherSideOptsOut(bool omitAtSource)
    {
        using var sender = new Journey();
        sender.Model.ApplySettings(new() { UnitId = 2, Address = 300 });
        sender.Model.ApplyCommandSettings(Seed());
        var file = sender.Model.CreateSetupSnapshot();
        var token = TestContext.Current.CancellationToken;
        await ModbusSetupTransfer.WriteAsync(sender.Path, omitAtSource ? file with { Commands = null } : file, token);
        var incoming = await ModbusSetupTransfer.ReadAsync(sender.Path, token);
        Assert.Equal(omitAtSource, incoming.Commands is null);
        using var receiver = new Journey();
        var local = Seed();
        local.Commands[0].Steps[0].Value = "123";
        receiver.Model.ApplyCommandSettings(local);
        var selection = new ModbusSetupSelection(receiver.Model, incoming, importing: true);
        await receiver.Model.ApplySetupAsync(selection.SelectedSetup(), receiver.Model.SetupRevision, token);
        Assert.Null(receiver.Model.CreatePersistablePollingSettingsSnapshot());
        Assert.Equal("300", receiver.Model.AddressText);
        Assert.Equal("123", receiver.Model.CreateCommandEditorSettings().Commands[0].Steps[0].Value);
        Assert.Equal(0, receiver.Service.NonCommandCalls);
    }

    [Fact]
    public async Task InvalidOrOutdatedSetupCannotReplaceAnyPartOfTheTab()
    {
        using var journey = new Journey();
        var model = journey.Model;
        model.ApplySettings(new() { UnitId = 9 });
        model.ApplyCommandSettings(Seed());
        var setup = model.CreateSetupSnapshot();
        var revision = model.SetupRevision;
        model.AddressText = "70000";
        Assert.Throws<ArgumentException>(() => model.CreateSetupSnapshot());
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.ApplySetupAsync(setup, revision, token));
        Assert.Equal("70000", model.AddressText);
        model.AddressText = "50";
        revision = model.SetupRevision;
        model.SelectedCommand = model.CommandChoices[1];
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.ApplySetupAsync(setup, revision, token));
        setup.Commands!.Commands[0].Steps[0].UnitId = 0;
        await Assert.ThrowsAnyAsync<ArgumentException>(() => model.ApplySetupAsync(setup, model.SetupRevision, token));
        Assert.Equal("50", model.AddressText);
        Assert.Equal("stop", model.SelectedCommand!.Id);
    }

    [Fact]
    public async Task SetupReaderRejectsPartialAmbiguousUnrelatedAndOversizeFiles()
    {
        using var journey = new Journey();
        journey.Model.ApplySettings(new() { UnitId = 7 });
        var file = journey.Model.CreateSetupSnapshot();
        var token = TestContext.Current.CancellationToken;
        await ModbusSetupTransfer.WriteAsync(journey.Path, file, token);
        var original = await File.ReadAllTextAsync(journey.Path, token);
        var broken = System.Text.Json.Nodes.JsonNode.Parse(original)!;
        broken["Reads"]!["Groups"]![0]!["Settings"]!.AsObject().Remove("Items");
        foreach (var bad in new[] { "{}", "{", new string(' ', 8 * 1024 * 1024 + 1), broken.ToJsonString(),
            original.Replace(file.Format, "unknown-version"), original.Replace("\"UnitId\"", "\"UnitId\":1,\"UnitId\""),
            JsonSerializer.Serialize(new AppProfile()) })
        {
            await File.WriteAllTextAsync(journey.Path, bad, token);
            await Assert.ThrowsAsync<InvalidDataException>(() => ModbusSetupTransfer.ReadAsync(journey.Path, token));
        }
        Assert.Equal("7", journey.Model.UnitText);
    }

    [Fact]
    public async Task AuthorSequenceWithNewNavigationApplySaveReloadThenExplicitRunKeepsOnlyRealDrafts()
    {
        using var journey = new Journey();
        var revision = journey.Model.CommandSettingsRevision;
        var editor = new ModbusCommandEditorViewModel(journey.Model.CreateCommandEditorSettings());
        editor.NewCommand();
        editor.NewStep();
        Assert.True(editor.TryApply(out var empty), editor.Error);
        Assert.Empty(empty.Commands);
        Assert.Null(empty.SelectedCommandId);

        editor.CommandNameText = "RAM startup";
        foreach (var value in new[] { "6", "7", "15" })
        {
            Fill(editor, 1, 0x1010, value);
            editor.NewStep(); // Valid draft included; the next untouched draft is empty.
        }
        editor.NewCommand();
        var sequenceId = Assert.Single(editor.Items).Definition!.Id;
        editor.CommandNameText = "Another product";
        Fill(editor, 7, 520, "99");
        editor.NewCommand();
        editor.NewStep();
        editor.SelectedCommand = editor.Items[0];
        Assert.True(editor.TryApply(out var applied), editor.Error);
        Assert.Equal(2, applied.Commands.Count);
        Assert.Equal(sequenceId, applied.SelectedCommandId);
        Assert.Equal(new[] { "6", "7", "15" }, applied.Commands[0].Steps.Select(step => step.Value));

        journey.Model.ApplyCommandSettings(applied, revision);
        Assert.Equal(sequenceId, journey.Model.SelectedCommand!.Id);
        Assert.Empty(journey.Service.Commands);
        Assert.False(journey.Model.ExecuteCommand.CanExecute(null));
        // Neither dialog objects nor returned Apply data may retain the live model.
        applied.Commands[0].Steps[0].Value = "54321";
        editor.ValueText = "999";
        Assert.Equal("6", journey.Model.CreatePersistableCommandSettingsSnapshot()!.Commands[0].Steps[0].Value);

        await journey.SaveAndReloadAsync();
        Assert.Equal(sequenceId, journey.Model.SelectedCommand!.Id);
        Assert.Equal(2, journey.Model.CommandChoices.Count);
        Assert.Empty(journey.Service.Commands);
        Assert.False(journey.Model.ExecuteCommand.CanExecute(null));
        journey.Connected = true;
        Assert.True(journey.Model.ExecuteCommand.CanExecute(null));
        await journey.Model.ExecuteSelectedCommandAsync();
        var executed = Assert.Single(journey.Service.Commands);
        Assert.Equal(sequenceId, executed.Id);
        Assert.Equal(new[] { "6", "7", "15" }, executed.Steps.Select(step => step.Value));
        Assert.All(executed.Steps, step =>
        {
            Assert.Equal(1, step.UnitId);
            Assert.Equal(0x1010, step.Item.Address);
        });
    }

    [Fact]
    public async Task CancelAfterAutomaticInclusionAndInvalidDraftCannotLeakIntoProfileOrNextRun()
    {
        using var journey = new Journey();
        journey.Model.ApplyCommandSettings(Seed());
        await journey.Model.SaveSettingsAsync();
        Assert.Empty(journey.Model.Error);
        var saved = await File.ReadAllTextAsync(journey.Path);
        var revision = journey.Model.CommandSettingsRevision;
        var original = Serialize(journey.Model.CreatePersistableCommandSettingsSnapshot());
        var editor = new ModbusCommandEditorViewModel(journey.Model.CreateCommandEditorSettings());
        editor.ValueText = "15";
        editor.NewStep();
        editor.SelectedCommand = editor.Items[1];
        Assert.Equal("15", editor.Items[0].Definition!.Steps[0].Value);
        var selected = editor.SelectedCommand;
        editor.UnitText = "0";
        editor.SelectedCommand = editor.Items[0];
        editor.NewCommand();
        Assert.False(editor.TryApply(out _));
        Assert.Same(selected, editor.SelectedCommand);
        Assert.Equal("0", editor.UnitText);
        // Cancel follows the real caller's non-Primary path: do not apply the
        // editor result, even though navigation updated its private command list.
        Assert.Equal(revision, journey.Model.CommandSettingsRevision);
        Assert.Equal(original, Serialize(journey.Model.CreatePersistableCommandSettingsSnapshot()));
        Assert.Equal(saved, await File.ReadAllTextAsync(journey.Path));
        var reopened = new ModbusCommandEditorViewModel(journey.Model.CreateCommandEditorSettings());
        Assert.Equal("6", reopened.ValueText);
        Assert.Equal("1", reopened.UnitText);

        await journey.SaveAndReloadAsync();
        Assert.Equal(original, Serialize(journey.Model.CreatePersistableCommandSettingsSnapshot()));
        Assert.Empty(journey.Service.Commands);
        journey.Connected = true;
        await journey.Model.ExecuteSelectedCommandAsync();
        var executed = Assert.Single(journey.Service.Commands);
        Assert.Equal("start", executed.Id);
        Assert.Equal("6", Assert.Single(executed.Steps).Value);
        Assert.Equal(1, executed.Steps[0].UnitId);
    }

    [Fact]
    public async Task RepairInvalidDraftThenSelectAnotherCommandSaveReloadAndRunKeepsThatIdentity()
    {
        using var journey = new Journey();
        journey.Model.ApplyCommandSettings(Seed());
        var editor = new ModbusCommandEditorViewModel(journey.Model.CreateCommandEditorSettings());
        var revision = journey.Model.CommandSettingsRevision;
        var first = editor.SelectedCommand;
        editor.ValueText = "not a number";
        editor.SelectedCommand = editor.Items[1];
        Assert.Same(first, editor.SelectedCommand);
        Assert.Equal("not a number", editor.ValueText);
        Assert.False(editor.TryApply(out _));
        Assert.Equal("start", journey.Model.SelectedCommand!.Id);
        Assert.Empty(journey.Service.Commands);

        editor.ValueText = "15";
        editor.SelectedCommand = editor.Items[1];
        Assert.Equal("stop", editor.SelectedCommand!.Definition!.Id);
        Assert.Equal("99", editor.ValueText);
        Assert.True(editor.TryApply(out var applied), editor.Error);
        journey.Model.ApplyCommandSettings(applied, revision);
        await journey.SaveAndReloadAsync();
        Assert.Equal("stop", journey.Model.SelectedCommand!.Id);
        Assert.Equal("15", journey.Model.CreatePersistableCommandSettingsSnapshot()!.Commands[0].Steps[0].Value);
        Assert.Contains("ID 7", journey.Model.CommandTargetPreview);
        Assert.Empty(journey.Service.Commands);

        journey.Connected = true;
        await journey.Model.ExecuteSelectedCommandAsync();
        var executed = Assert.Single(journey.Service.Commands);
        Assert.Equal("stop", executed.Id);
        var step = Assert.Single(executed.Steps);
        Assert.Equal(7, step.UnitId);
        Assert.Equal(520, step.Item.Address);
        Assert.Equal("99", step.Value);
    }

    [Fact]
    public async Task DuplicateCommandAndStepRemainPrivateAcrossApplyProfileClonesAndSelectedRun()
    {
        using var journey = new Journey();
        var seed = Seed();
        seed.Commands.RemoveAt(1);
        seed.Commands[0].Steps[0].Item.ValueNames = [new() { Value = 6, Name = "Start" }];
        seed.Commands[0].Steps[0].Value = "Start";
        journey.Model.ApplyCommandSettings(seed);
        var editor = new ModbusCommandEditorViewModel(journey.Model.CreateCommandEditorSettings());
        Assert.True(editor.DuplicateCommand(), editor.Error);
        var copyId = editor.SelectedCommand!.Definition!.Id;
        Assert.NotEqual("start", copyId);
        editor.CommandNameText = "Copied recipe";
        Assert.True(editor.DuplicateStep(), editor.Error);
        editor.ValueNamesText = "6=Start\n15=Copied";
        editor.ValueText = "Copied";
        editor.AddressText = "4113";
        editor.VerificationIndex = 1;
        editor.StatusFunctionIndex = 3;
        editor.StatusAddressText = "4103";
        editor.MaskText = "1";
        editor.ExpectedText = "1";
        editor.SelectedStep = editor.Steps[0];
        Assert.True(editor.TryApply(out var applied), editor.Error);
        journey.Model.ApplyCommandSettings(applied);
        applied.Commands[1].Steps[1].Item.ValueNames[1].Name = "Detached apply object";
        editor.Items[0].Definition!.Steps[0].Item.ValueNames[0].Name = "Detached editor";
        seed.Commands[0].Steps[0].Item.ValueNames[0].Name = "Detached source";

        await journey.SaveAndReloadAsync();
        var restored = journey.Model.CreatePersistableCommandSettingsSnapshot()!;
        Assert.Equal(copyId, journey.Model.SelectedCommand!.Id);
        Assert.Equal(new[] { "start", copyId }, restored.Commands.Select(command => command.Id));
        Assert.Equal("Start", Assert.Single(restored.Commands[0].Steps[0].Item.ValueNames).Name);
        Assert.Equal(ModbusCommandVerificationMode.ReadBack, restored.Commands[0].Steps[0].Verification.Mode);
        Assert.Equal(new[] { "Start", "Copied" }, restored.Commands[1].Steps.Select(step => step.Value));
        restored.Commands[1].Steps[1].Verification.Address = 999;
        restored.Commands[1].Steps[1].Item.ValueNames.Clear();
        Assert.Empty(journey.Service.Commands);

        journey.Connected = true;
        await journey.Model.ExecuteSelectedCommandAsync();
        var executed = Assert.Single(journey.Service.Commands);
        Assert.Equal(copyId, executed.Id);
        Assert.Equal(2, executed.Steps.Count);
        Assert.Equal(new ushort[] { 15 }, executed.Steps[1].EncodeValues());
        Assert.Equal(4113, executed.Steps[1].Item.Address);
        Assert.Equal(4103, executed.Steps[1].Verification.Address);
        Assert.Equal(ModbusCommandVerificationMode.Status, executed.Steps[1].Verification.Mode);
        Assert.Equal("Copied", executed.Steps[1].Item.ValueNames[1].Name);
    }

    private static void Fill(ModbusCommandEditorViewModel editor, int unit, int address, string value)
    {
        editor.UnitText = unit.ToString(CultureInfo.InvariantCulture);
        editor.AddressText = address.ToString(CultureInfo.InvariantCulture);
        editor.ValueText = value;
    }

    private static string Serialize(ModbusCommandSettings? settings) => JsonSerializer.Serialize(settings);

    private static ModbusCommandSettings Seed() => new()
    {
        SelectedCommandId = "start",
        Commands =
        [
            new() { Id = "start", Name = "Start", Steps = [Step(1, 0x1010, "6")] },
            new() { Id = "stop", Name = "Another device", Steps = [Step(7, 520, "99")] }
        ]
    };

    private static ModbusCommandStep Step(int unit, int address, string value) => new()
    {
        Name = "Write", UnitId = unit, Function = 3, Value = value,
        Item = new() { Address = address, Access = ModbusItemAccess.ReadWrite }
    };

    private sealed class Journey : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SerialMonitor.Tests", Guid.NewGuid().ToString("N"));
        private readonly ProfileService _profiles = new();
        private AppProfile _profile;
        public string Path => System.IO.Path.Combine(_directory, "journey.json");
        public RecordingMonitor Service { get; } = new();
        public ModbusRtuViewModel Model { get; private set; }
        public bool Connected { get; set; }
        public int Saves { get; private set; }

        public Journey()
        {
            Directory.CreateDirectory(_directory);
            _profile = _profiles.CreateDefaultProfile();
            _profile.ModbusPolling = new();
            Model = NewModel();
            Model.ApplySettings(_profile.ModbusSettings);
            Model.ApplySavedPollingSettings(_profile.ModbusPolling);
        }

        private ModbusRtuViewModel NewModel() => new(Service, () => Connected, SaveAsync, () => { });

        private async Task SaveAsync()
        {
            // Same three configuration snapshots used by MainViewModel's profile
            // creation; no runtime state or execution is persisted.
            _profile.ModbusSettings = Model.CreatePersistableSettingsSnapshot();
            _profile.ModbusPolling = Model.CreatePersistablePollingSettingsSnapshot();
            _profile.ModbusCommands = Model.CreatePersistableCommandSettingsSnapshot();
            await _profiles.SaveAsync(Path, _profile, CancellationToken.None);
            Assert.Null(_profiles.LastError);
            Saves++;
        }

        public async Task SaveAndReloadAsync()
        {
            Assert.False(Connected); // The real app requires disconnect before profile reload.
            var before = Saves;
            await Model.SaveSettingsAsync();
            Assert.Empty(Model.Error);
            Assert.Equal(before + 1, Saves);
            _profile = await new ProfileService().LoadAsync(Path, CancellationToken.None);
            Model = NewModel();
            Model.ApplySettings(_profile.ModbusSettings);
            Model.ApplySavedPollingSettings(_profile.ModbusPolling);
            Model.ApplySavedCommandSettings(_profile.ModbusCommands);
            Assert.Equal(0, Service.NonCommandCalls);
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }

    private sealed class RecordingMonitor : IModbusRtuMonitorService, IModbusRtuCommandService
    {
        public List<ModbusCommandDefinition> Commands { get; } = [];
        public int NonCommandCalls { get; private set; }
        public bool IsBusy => false;
        public ModbusMonitorSnapshot GetSnapshot() => new(0, ModbusMonitorState.Idle, false, false, null, null, 0, 0, null, null, false);
        public ModbusCommandSnapshot GetCommandSnapshot() => new(0, null, null, ModbusCommandState.Idle, false, 0, [], null);
        public Task ExecuteCommandAsync(ModbusCommandDefinition command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            command.Validate();
            Commands.Add(command.Clone());
            return Task.CompletedTask;
        }
        public Task RunAsync(ModbusMonitorSettings settings, bool repeat, CancellationToken cancellationToken)
        {
            NonCommandCalls++;
            throw new InvalidOperationException("Authoring and loading must not start a read or polling.");
        }
        public Task WriteAsync(ModbusMonitorSettings settings, int address, IReadOnlyList<ushort> values, CancellationToken cancellationToken)
        {
            NonCommandCalls++;
            throw new InvalidOperationException("Authoring and loading must not issue a direct write.");
        }
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
