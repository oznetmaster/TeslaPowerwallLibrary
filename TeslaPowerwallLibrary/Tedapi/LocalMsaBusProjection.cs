// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeslaPowerwallLibrary.Tedapi;

internal static class LocalMsaBusProjection
	{
	internal const string Connected = "ISLAND_GridConnected_Connected";
	internal const string Islanded = "ISLAND_GridConnected_Island";

	/// <summary>Reconstructs available legacy measurements when a gateway reports an explicitly absent bus.</summary>
	/// <remarks>The component signals and identities remain available independently. Pairing follows verified
	/// PW2 module ordering and reported serials. Ambiguous or unreported values remain null.</remarks>
	internal static LocalTelemetry Restore (LocalTelemetry telemetry)
		{
		if (telemetry.EnergyBus is not { Devices: null } energyBus ||
			telemetry.Components?.TryGetValue ("msa", out var msa) != true || msa is null || msa.Count == 0)
			return telemetry;
		var identified = msa.Where (component => !string.IsNullOrWhiteSpace (component?.SerialNumber)).ToArray ();
		var thermal = identified.Where (component => LocalBatteryProjection.MsaFamily (component) == "THC").ToArray ();
		var modules = LocalBatteryProjection.PairMsaModules (identified, thermal.Select (component => component.SerialNumber!).ToArray ());
		var pods = Families (identified, "POD_");
		var inverters = Families (identified, "PVAC_").Where (pair => pair.Value.Has ("PVAC_")).ToDictionary (pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
		var strings = Families (identified, "PVS_").Where (pair => pair.Value.Has ("PVS_")).ToDictionary (pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
		var sync = Families (identified, "SYNC_");
		var meter = Families (identified, "MSA_");
		var gateway = sync.Count == 1 ? sync.Single ().Value : null;
		var meterAssembly = meter.Count == 1 ? meter.Single ().Value : null;
		string? connection = GridFromComponents (msa);
		if (thermal.Length == 0 && inverters.Count == 0 && gateway is null && meterAssembly is null && connection is null)
			return telemetry;
		var bus = new LocalEnergyBusDevices
			{
			ThermalControllers = thermal.Select (component => new LocalThermalControllerBus { PartNumber = component.PartNumber, SerialNumber = component.SerialNumber }).ToArray (),
			BatteryInverters = thermal.Select (component => modules.TryGetValue (component.SerialNumber!, out var module)
				? Inverter (new SignalSet (new[] { module })) : new LocalBatteryInverterBus ()).ToArray (),
			BatteryEnergy = thermal.Select (component => modules.TryGetValue (component.SerialNumber!, out var module) && pods.TryGetValue (module.SerialNumber!, out var pod)
				? new LocalBatteryEnergyBus { Energy = BatteryEnergy (pod) } : new LocalBatteryEnergyBus ()).ToArray (),
			SolarInverters = inverters.Values.Select (SolarInverter).ToArray (),
			SolarStrings = inverters.Keys.Select (serial => strings.TryGetValue (serial, out var matched)
				? new LocalSolarStringsBus { Status = SolarStrings (matched) }
				: inverters.Count == 1 && strings.Count == 1 ? new LocalSolarStringsBus { Status = SolarStrings (strings.Single ().Value) } : new LocalSolarStringsBus ()).ToArray (),
			Sync = gateway is null ? null : new LocalSyncBus
				{
				PartNumber = gateway.PartNumber, SerialNumber = gateway.SerialNumber,
				MeterX = MeterX (gateway), MeterY = MeterY (gateway)
				},
			MeterAssembly = meterAssembly is null ? null : new LocalMeterAssemblyBus
				{
				PartNumber = meterAssembly.PartNumber, SerialNumber = meterAssembly.SerialNumber, MeterZ = MeterZ (meterAssembly)
				},
			Islander = connection is null && gateway is null ? null : new LocalIslanderBus
				{
				GridConnection = connection is null ? null : new LocalGridConnectionBus { GridConnected = connection },
				AcMeasurements = gateway is null ? null : Islander (gateway)
				}
			};
		return telemetry with { EnergyBus = energyBus with { Devices = bus } };
		}

	private static Dictionary<string, SignalSet> Families (IEnumerable<LocalComponent> components, string prefix) =>
		components.Where (component => (component.Signals ?? Array.Empty<LocalSignal> ()).Any (signal => signal?.Name?.StartsWith (prefix, StringComparison.Ordinal) == true))
			.GroupBy (component => component.SerialNumber!, StringComparer.Ordinal)
			.ToDictionary (group => group.Key, group => new SignalSet (group), StringComparer.Ordinal);

	private static LocalBatteryInverterBus Inverter (SignalSet signals) => new ()
		{
		Status = InverterStatus (signals), AcMeasurements = InverterAc (signals), PowerCapability = InverterCapability (signals)
		};

	private static LocalSolarInverterBus SolarInverter (SignalSet signals) => new ()
		{
		PartNumber = signals.PartNumber, SerialNumber = signals.SerialNumber,
		Status = SolarStatus (signals), Measurements = SolarMeasurements (signals)
		};

	private static LocalSolarInverterStatus? SolarStatus (SignalSet signals) => signals.Has ("PVAC_") ? new ()
		{
		PowerWatts = signals.Number ("PVAC_Pout"),
		State = signals.Text ("PVAC_State"),
		VoltageVolts = signals.Number ("PVAC_Vout"),
		FrequencyHertz = signals.Number ("PVAC_Fout"),
		} : null;

	private static LocalSolarInverterMeasurements? SolarMeasurements (SignalSet signals) => signals.Has ("PVAC_") ? new ()
		{
		FanSpeedRpm = signals.Number ("PVAC_Fan_Speed_Actual_RPM"),
		FanTargetSpeedRpm = signals.Number ("PVAC_Fan_Speed_Target_RPM"),
		CurrentAAmps = signals.Number ("PVAC_PVCurrent_A"),
		VoltageAVolts = signals.Number ("PVAC_PVMeasuredVoltage_A"),
		CurrentBAmps = signals.Number ("PVAC_PVCurrent_B"),
		VoltageBVolts = signals.Number ("PVAC_PVMeasuredVoltage_B"),
		CurrentCAmps = signals.Number ("PVAC_PVCurrent_C"),
		VoltageCVolts = signals.Number ("PVAC_PVMeasuredVoltage_C"),
		CurrentDAmps = signals.Number ("PVAC_PVCurrent_D"),
		VoltageDVolts = signals.Number ("PVAC_PVMeasuredVoltage_D"),
		Line1GroundVolts = signals.Number ("PVAC_VL1Ground"),
		Line2GroundVolts = signals.Number ("PVAC_VL2Ground"),
		} : null;

	private static LocalSolarStringsStatus? SolarStrings (SignalSet signals) => signals.Has ("PVS_") ? new ()
		{
		State = signals.Text ("PVS_State"),
		LineVoltageVolts = signals.Number ("PVS_vLL"),
		SelfTestState = signals.Text ("PVS_SelfTestState"),
		StringAConnected = signals.Flag ("PVS_StringA_Connected"),
		StringBConnected = signals.Flag ("PVS_StringB_Connected"),
		StringCConnected = signals.Flag ("PVS_StringC_Connected"),
		StringDConnected = signals.Flag ("PVS_StringD_Connected"),
		} : null;

	private static LocalBatteryInverterStatus? InverterStatus (SignalSet signals) => signals.Has ("PINV_") ? new ()
		{
		PowerWatts = signals.Number ("PINV_Pout"),
		VoltageVolts = signals.Number ("PINV_Vout"),
		FrequencyHertz = signals.Number ("PINV_Fout"),
		State = signals.Text ("PINV_State"),
		GridState = signals.Text ("PINV_GridState"),
		} : null;

	private static LocalBatteryAcMeasurements? InverterAc (SignalSet signals) => signals.Has ("PINV_") ? new ()
		{
		Split1Volts = signals.Number ("PINV_VSplit1"),
		Split2Volts = signals.Number ("PINV_VSplit2"),
		} : null;

	private static LocalBatteryPowerCapability? InverterCapability (SignalSet signals) => signals.Has ("PINV_") ? new ()
		{
		NominalPowerWatts = signals.Number ("PINV_Pnom"),
		} : null;

	private static LocalLegacyBatteryEnergy? BatteryEnergy (SignalSet signals) => signals.Has ("POD_") ? new ()
		{
		RemainingWattHours = signals.Number ("POD_nom_energy_remaining"),
		FullCapacityWattHours = signals.Number ("POD_nom_full_pack_energy"),
		} : null;

	private static LocalMeterXBus? MeterX (SignalSet signals) => signals.Has ("METER_X_") ? new ()
		{
		RealPowerAWatts = signals.Number ("METER_X_CTA_InstRealPower"),
		ReactivePowerAVars = signals.Number ("METER_X_CTA_InstReactivePower"),
		CurrentAAmps = signals.Number ("METER_X_CTA_I"),
		Line1NeutralVolts = signals.Number ("METER_X_VL1N"),
		RealPowerBWatts = signals.Number ("METER_X_CTB_InstRealPower"),
		ReactivePowerBVars = signals.Number ("METER_X_CTB_InstReactivePower"),
		CurrentBAmps = signals.Number ("METER_X_CTB_I"),
		Line2NeutralVolts = signals.Number ("METER_X_VL2N"),
		RealPowerCWatts = signals.Number ("METER_X_CTC_InstRealPower"),
		ReactivePowerCVars = signals.Number ("METER_X_CTC_InstReactivePower"),
		CurrentCAmps = signals.Number ("METER_X_CTC_I"),
		Line3NeutralVolts = signals.Number ("METER_X_VL3N"),
		} : null;

	private static LocalMeterYBus? MeterY (SignalSet signals) => signals.Has ("METER_Y_") ? new ()
		{
		RealPowerAWatts = signals.Number ("METER_Y_CTA_InstRealPower"),
		ReactivePowerAVars = signals.Number ("METER_Y_CTA_InstReactivePower"),
		CurrentAAmps = signals.Number ("METER_Y_CTA_I"),
		Line1NeutralVolts = signals.Number ("METER_Y_VL1N"),
		RealPowerBWatts = signals.Number ("METER_Y_CTB_InstRealPower"),
		ReactivePowerBVars = signals.Number ("METER_Y_CTB_InstReactivePower"),
		CurrentBAmps = signals.Number ("METER_Y_CTB_I"),
		Line2NeutralVolts = signals.Number ("METER_Y_VL2N"),
		RealPowerCWatts = signals.Number ("METER_Y_CTC_InstRealPower"),
		ReactivePowerCVars = signals.Number ("METER_Y_CTC_InstReactivePower"),
		CurrentCAmps = signals.Number ("METER_Y_CTC_I"),
		Line3NeutralVolts = signals.Number ("METER_Y_VL3N"),
		} : null;

	private static LocalIslanderAcMeasurements? Islander (SignalSet signals) => signals.Has ("ISLAND_") ? new ()
		{
		GridState = signals.Text ("ISLAND_GridState"),
		MainLine1NeutralVolts = signals.Number ("ISLAND_VL1N_Main"),
		MainLine1FrequencyHertz = signals.Number ("ISLAND_FreqL1_Main"),
		MainLine2NeutralVolts = signals.Number ("ISLAND_VL2N_Main"),
		MainLine2FrequencyHertz = signals.Number ("ISLAND_FreqL2_Main"),
		MainLine3NeutralVolts = signals.Number ("ISLAND_VL3N_Main"),
		MainLine3FrequencyHertz = signals.Number ("ISLAND_FreqL3_Main"),
		LoadLine1NeutralVolts = signals.Number ("ISLAND_VL1N_Load"),
		LoadLine1FrequencyHertz = signals.Number ("ISLAND_FreqL1_Load"),
		LoadLine2NeutralVolts = signals.Number ("ISLAND_VL2N_Load"),
		LoadLine2FrequencyHertz = signals.Number ("ISLAND_FreqL2_Load"),
		LoadLine3NeutralVolts = signals.Number ("ISLAND_VL3N_Load"),
		LoadLine3FrequencyHertz = signals.Number ("ISLAND_FreqL3_Load"),
		} : null;

	private static LocalMeterZBus? MeterZ (SignalSet signals) => signals.Has ("METER_Z_") ? new ()
		{
		RealPowerAWatts = signals.Number ("METER_Z_CTA_InstRealPower"),
		ReactivePowerAVars = signals.Number ("METER_Z_CTA_InstReactivePower"),
		CurrentAAmps = signals.Number ("METER_Z_CTA_I"),
		Line1GroundVolts = signals.Number ("METER_Z_VL1G"),
		RealPowerBWatts = signals.Number ("METER_Z_CTB_InstRealPower"),
		ReactivePowerBVars = signals.Number ("METER_Z_CTB_InstReactivePower"),
		CurrentBAmps = signals.Number ("METER_Z_CTB_I"),
		Line2GroundVolts = signals.Number ("METER_Z_VL2G"),
		RealPowerCWatts = signals.Number ("METER_Z_CTC_InstRealPower"),
		ReactivePowerCVars = signals.Number ("METER_Z_CTC_InstReactivePower"),
		CurrentCAmps = signals.Number ("METER_Z_CTC_I"),
		Line3GroundVolts = signals.Number ("METER_Z_VL3G"),
		} : null;

	internal static string? GridFromComponents (IEnumerable<LocalComponent> components)
		{
		string?[] states = components.SelectMany (component => component?.Signals ?? Array.Empty<LocalSignal> ())
			.Where (signal => signal?.Name == "ISLAND_GridConnected" && (signal.Value.HasValue || signal.TextValue is not null || signal.BoolValue.HasValue))
			.Select (signal => GridSignal (signal)).Distinct (StringComparer.Ordinal).ToArray ();
		return states.Length == 1 ? states[0] : null;
		}

	internal static string? GridSignal (LocalSignal signal) => signal.Value.HasValue ? null : signal.BoolValue switch
		{
			true => Connected,
			false => Islanded,
			_ => signal.TextValue is Connected or Islanded ? signal.TextValue : null
		};

	internal static string? GridStatus (LocalTelemetry telemetry)
		{
		if (telemetry.Control?.Islanding?.ContactorClosed is bool closed)
			return closed ? "SystemGridConnected" : "SystemIslandedActive";
		var grid = telemetry.EnergyBus?.Devices?.Islander?.GridConnection;
		string? state = grid is { IsMissing: not true, IsComplete: not false } ? grid.GridConnected : null;
		if (state is null && telemetry.EnergyBus is { Devices: null } && telemetry.Components?.TryGetValue ("msa", out var msa) == true)
			state = GridFromComponents (msa);
		return state switch { Connected => "SystemGridConnected", Islanded => "SystemIslandedActive", _ => null };
		}

	private sealed class SignalSet
		{
		private readonly Dictionary<string, object?> _values;
		internal string? PartNumber { get; }
		internal string? SerialNumber { get; }
		internal SignalSet (IEnumerable<LocalComponent> components)
			{
			var records = components.ToArray ();
			PartNumber = records.Select (component => component.PartNumber).Where (part => !string.IsNullOrWhiteSpace (part)).Distinct (StringComparer.Ordinal).Take (2).ToArray () is { Length: 1 } parts ? parts[0] : null;
			SerialNumber = records.First ().SerialNumber;
			_values = records.SelectMany (component => component.Signals ?? Array.Empty<LocalSignal> ())
				.Where (signal => !string.IsNullOrWhiteSpace (signal?.Name))
				.GroupBy (signal => signal.Name!, StringComparer.Ordinal)
				.ToDictionary (group => group.Key, group => Agreement (group), StringComparer.Ordinal);
			}
		private static object? Agreement (IEnumerable<LocalSignal> signals)
			{
			object?[] values = signals.Select (signal => signal.BoolValue is bool flag ? (object)flag : signal.TextValue is string text ? text : signal.Value)
				.Where (value => value is not null).Distinct ().Take (2).ToArray ();
			return values.Length == 1 ? values[0] : null;
			}
		internal double? Number (string name) => _values.TryGetValue (name, out var value) && value is double number ? number : null;
		internal string? Text (string name) => _values.TryGetValue (name, out var value) ? value as string : null;
		internal bool? Flag (string name) => _values.TryGetValue (name, out var value) && value is bool flag ? flag : null;
		internal bool Has (string prefix) => _values.Any (pair => pair.Key.StartsWith (prefix, StringComparison.Ordinal) && pair.Value is not null);
		}
	}

internal sealed class GridConnectionConverter : JsonConverter<string>
	{
	public override string? Read (ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
		{
			JsonTokenType.True => LocalMsaBusProjection.Connected,
			JsonTokenType.False => LocalMsaBusProjection.Islanded,
			JsonTokenType.String => reader.GetString (),
			JsonTokenType.Number => reader.GetDecimal ().ToString (System.Globalization.CultureInfo.InvariantCulture),
			_ => throw new JsonException ("Expected a grid-connection enum or boolean.")
		};
	public override void Write (Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue (value);
	}
