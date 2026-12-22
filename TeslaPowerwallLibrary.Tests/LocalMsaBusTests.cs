// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Text.Json;
using TeslaPowerwallLibrary.Models;
using TeslaPowerwallLibrary.Tedapi;

namespace TeslaPowerwallLibrary.Tests;

[TestFixture]
public sealed class LocalMsaBusTests
	{
	internal const string MissingBus = """
		{"esCan":{"bus":null},"control":{"systemStatus":{"nominalEnergyRemainingWh":0,"nominalFullPackEnergyWh":13500}}}
		""";
	// Sanitized representative fixture: separate package/module serials and a gateway with mixed signals.
	internal const string Expanded = """
		{"esCan":{"bus":null},"components":{"msa":[
		{"partNumber":"gateway-part","serialNumber":"sync","signals":[{"name":"SYNC_Uptime","value":5000},{"name":"ISLAND_GridConnected","boolValue":true},{"name":"ISLAND_VL1N_Main","value":230},{"name":"ISLAND_FreqL1_Main","value":50},{"name":"METER_X_CTA_InstRealPower","value":-50},{"name":"METER_Y_CTA_I","value":0}]},
		{"partNumber":"pack-part","serialNumber":"package","signals":[{"name":"THC_State","textValue":"ACTIVE"}]},
		{"serialNumber":"module","signals":[{"name":"PINV_Pout","value":-1250},{"name":"PINV_Pnom","value":5000},{"name":"PINV_Fout","value":50},{"name":"PINV_GridState","textValue":"Grid_Compliant"}]},
		{"serialNumber":"module","signals":[{"name":"POD_nom_energy_remaining","value":0},{"name":"POD_nom_full_pack_energy","value":13500}]},
		{"partNumber":"solar-part","serialNumber":"solar","signals":[{"name":"PVAC_Pout","value":1200},{"name":"PVAC_PVCurrent_A","value":0},{"name":"PVAC_PVMeasuredVoltage_A","value":110}]},
		{"serialNumber":"solar","signals":[{"name":"PVS_StringA_Connected","boolValue":false}]},
		{"signals":[{"name":"ISLAND_GridConnected","textValue":"ISLAND_GridConnected_Connected"}]}
		]}}
		""";

	[Test]
	public void MissingBusProjectsIdentifiedInverterEnergySolarAndGrid ()
		{
		var data = LocalMsaBusProjection.Restore (JsonSerializer.Deserialize<LocalTelemetry> (Expanded)!);
		var bus = data.EnergyBus!.Devices!;
		var inverter = bus.BatteryInverters!.Single ();
		var energy = bus.BatteryEnergy!.Single ().Energy!;
		var solar = bus.SolarInverters!.Single ();
		Assert.That (bus.ThermalControllers!.Single ().SerialNumber, Is.EqualTo ("package"));
		Assert.That (inverter.Status!.PowerWatts, Is.EqualTo (-1250));
		Assert.That (inverter.PowerCapability!.NominalPowerWatts, Is.EqualTo (5000));
		Assert.That (energy.RemainingWattHours, Is.Zero);
		Assert.That (energy.FullCapacityWattHours, Is.EqualTo (13500));
		Assert.That (solar.Status!.PowerWatts, Is.EqualTo (1200));
		Assert.That (solar.Measurements!.CurrentAAmps, Is.Zero);
		Assert.That (solar.Measurements.VoltageBVolts, Is.Null);
		Assert.That (bus.SolarStrings!.Single ().Status!.StringAConnected, Is.False);
		Assert.That (bus.Sync!.MeterX!.RealPowerAWatts, Is.EqualTo (-50));
		Assert.That (bus.Sync.MeterY!.CurrentAAmps, Is.Zero);
		Assert.That (bus.Islander!.AcMeasurements!.MainLine1NeutralVolts, Is.EqualTo (230));
		Assert.That (bus.Islander.AcMeasurements.MainLine1FrequencyHertz, Is.EqualTo (50));
		Assert.That (LocalMsaBusProjection.GridStatus (data), Is.EqualTo ("SystemGridConnected"));
		var blocks = LocalBatteryProjection.ApplyLegacy (new[] { new BatteryBlock { PackageSerialNumber = "package", Type = "Powerwall2" } }, bus)!;
		Assert.That (blocks.Single ().NominalEnergyRemaining, Is.Zero);
		Assert.That (blocks.Single ().PowerOut, Is.EqualTo (-1250));
		var vitals = LocalVitalsProjection.Create (new LocalDeviceSnapshot { Controller = data }, "fixture-din");
		Assert.That (vitals["fixture-din/bus/ISLANDER/0"]["ISLAND_GridConnected"], Is.EqualTo (LocalMsaBusProjection.Connected));
		Assert.That (vitals["fixture-din/msa/0/sync"]["ISLAND_GridConnected"], Is.EqualTo (LocalMsaBusProjection.Connected));
		}

	[TestCase ("true", "ISLAND_GridConnected_Connected")]
	[TestCase ("false", "ISLAND_GridConnected_Island")]
	[TestCase ("\"ISLAND_GridConnected_Connected\"", "ISLAND_GridConnected_Connected")]
	[TestCase ("null", null)]
	public void GridConnectionAcceptsBooleanAndLegacyEnum (string wireValue, string? expected)
		{
		LocalGridConnectionBus data = JsonSerializer.Deserialize<LocalGridConnectionBus> ("{\"ISLAND_GridConnected\":" + wireValue + "}")!;
		Assert.That (data.GridConnected, Is.EqualTo (expected));
		}

	[Test]
	public void MissingBusDoesNotGuessAmbiguousModulesOrGrid ()
		{
		string response = Expanded.Replace ("\"serialNumber\":\"module\",\"signals\":[{\"name\":\"PINV_Pout\"", "\"serialNumber\":\"package\",\"signals\":[{\"name\":\"PINV_Pout\"")
			.Replace ("\"textValue\":\"ISLAND_GridConnected_Connected\"", "\"boolValue\":false");
		var data = LocalMsaBusProjection.Restore (JsonSerializer.Deserialize<LocalTelemetry> (response)!);
		Assert.That (data.EnergyBus!.Devices!.BatteryInverters!.Single ().Status, Is.Null);
		Assert.That (data.EnergyBus.Devices.BatteryEnergy!.Single ().Energy, Is.Null);
		Assert.That (LocalMsaBusProjection.GridStatus (data), Is.Null);
		}

	[Test]
	public void ExistingBusAndAbsentControllerArePreserved ()
		{
		var normal = JsonSerializer.Deserialize<LocalTelemetry> (Expanded.Replace ("\"bus\":null", "\"bus\":{}"))!;
		Assert.That (LocalMsaBusProjection.Restore (normal), Is.SameAs (normal));
		var absent = JsonSerializer.Deserialize<LocalTelemetry> (Expanded.Replace ("\"esCan\":{\"bus\":null}", "\"esCan\":null"))!;
		Assert.That (LocalMsaBusProjection.Restore (absent), Is.SameAs (absent));
		}
	}
