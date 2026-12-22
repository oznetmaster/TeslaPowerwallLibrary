// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;

using Google.Protobuf;

using TeslaPowerwallLibrary.Local;
using TeslaPowerwallLibrary.Models;
using TeslaPowerwallLibrary.Tedapi;

using Legacy = TeslaPowerwallLibrary.Tedapi.Protocol.Legacy;
using Signed = TeslaPowerwallLibrary.Tedapi.Protocol.Signed;

namespace TeslaPowerwallLibrary.Tests;

public sealed partial class TedapiTests
	{
	[TestCase (PowerwallLocalProtocol.Tedapi)]
	[TestCase (PowerwallLocalProtocol.TedapiSigned)]
	[TestCase (PowerwallLocalProtocol.TedapiBearer)]
	public async Task MissingBusQueryRecoversVitalsUsingUnsignedVariables (PowerwallLocalProtocol protocol)
		{
		using RSA key = TestRsaKey.Create ();
		int normal = 0, expanded = 0;
		string? signature = null;
		using var handler = new ScriptedHandler (async (request, _) =>
			{
			if (request.RequestUri!.AbsolutePath == "/api/login/Basic") return Text ("""{"token":"synthetic"}""");
			if (request.RequestUri.AbsolutePath == "/tedapi/din") return Text (DIN);
			var send = DecodeLegacyRequest (protocol, await request.Content!.ReadAsByteArrayAsync ()).Payload.Send;
			bool extended = send.B.Value.Contains ("POD_nom_energy_remaining");
			if (extended)
				{
				Assert.That (HexLower (send.Code.ToByteArray ()), Is.EqualTo (signature));
				Assert.That (send.B.Value, Does.Contain ("ISLAND_GridConnected").And.Contain ("PVAC_PVCurrent_D").And.Contain ("METER_Y_CTC_InstReactivePower"));
				expanded++;
				}
			else
				{
				if (send.B.Value != "{}") signature = HexLower (send.Code.ToByteArray ());
				normal++;
				}
			return WrapLegacyResponse (protocol, new Legacy.MessageEnvelope { Payload = new Legacy.QueryType { Recv = new Legacy.PayloadString { Text = extended ? LocalMsaBusTests.Expanded : LocalMsaBusTests.MissingBus } } });
			});
		using var client = new PowerwallTedapiClient (new PowerwallOptions { Host = "powerwall.test", GatewayPassword = "label", Password = "customer", LocalProtocol = protocol, LocalSigningKey = key, CacheExpireSeconds = int.MaxValue }, handler);
		await client.AuthenticateAsync ();
		var telemetry = await client.GetDetailedTelemetryAsync ();
		Assert.That (telemetry.EnergyBus!.Devices!.BatteryEnergy!.Single ().Energy!.RemainingWattHours, Is.Zero);
		Assert.That (normal, Is.EqualTo (1));
		Assert.That (expanded, Is.EqualTo (1));
		await client.GetDetailedTelemetryAsync (force: true);
		Assert.That (normal, Is.EqualTo (1), "Use the extended query directly once this gateway has answered it.");
		Assert.That (expanded, Is.EqualTo (2));
		string? result = await client.PollAsync ("/api/system_status/grid_status");
		Assert.That (JsonSerializer.Deserialize<GridStatusResponse> (result!)!.GridStatus, Is.EqualTo ("SystemGridConnected"));
		}

	[Test]
	public async Task MissingBusOptionalQueryFailureKeepsStandardReadAndBacksOff ()
		{
		int normal = 0, expanded = 0;
		using var handler = new ScriptedHandler (async (request, _) =>
			{
			if (request.RequestUri!.AbsolutePath == "/tedapi/din") return Text (DIN);
			var send = DecodeLegacyRequest (PowerwallLocalProtocol.Tedapi, await request.Content!.ReadAsByteArrayAsync ()).Payload.Send;
			if (send.B.Value.Contains ("POD_nom_energy_remaining"))
				{
				expanded++;
				return new System.Net.Http.HttpResponseMessage (System.Net.HttpStatusCode.BadRequest);
				}
			normal++;
			return WrapLegacyResponse (PowerwallLocalProtocol.Tedapi, new Legacy.MessageEnvelope { Payload = new Legacy.QueryType { Recv = new Legacy.PayloadString { Text = LocalMsaBusTests.MissingBus } } });
			});
		using var client = new PowerwallTedapiClient (new PowerwallOptions { Host = "powerwall.test", GatewayPassword = "label", LocalProtocol = PowerwallLocalProtocol.Tedapi }, handler);
		await client.AuthenticateAsync ();
		for (int i = 0; i < 2; i++)
			{
			var telemetry = await client.GetDetailedTelemetryAsync (force: true);
			Assert.That (telemetry.EnergyBus!.Devices, Is.Null);
			Assert.That (telemetry.Control!.SystemStatus!.RemainingWattHours, Is.Zero);
			}
		Assert.That (normal, Is.EqualTo (2));
		Assert.That (expanded, Is.EqualTo (1));
		}

	/// <summary>All local envelopes expose derated limits and identified PW2 counters through the public status API.</summary>
	/// <param name="protocol">Selected local transport.</param>
	[TestCase (PowerwallLocalProtocol.Tedapi), TestCase (PowerwallLocalProtocol.TedapiSigned), TestCase (PowerwallLocalProtocol.TedapiBearer)]
	public async Task Pw2Status_IntegratesLimitsSignalsAndCacheOnEveryTransport (PowerwallLocalProtocol protocol)
		{
		const string configuration = """{"site_info":{"nominal_system_power_ac":10},"battery_blocks":[{"vin":"part--package","type":"Powerwall2"}]}""";
		const string controller = """
			{"control":{"systemStatus":{"nominalFullPackEnergyWh":13500,"nominalEnergyRemainingWh":0},"batteryBlocks":[{"din":"part--package"}],"islanding":{"contactorClosed":false}},
			"esCan":{"bus":{"THC":[{"packageSerialNumber":"package"}],"PINV":[{"PINV_PowerCapability":{"isMIA":false,"PINV_Pnom":9200}}]}},
			"components":{"msa":[{"serialNumber":"package","signals":[{"name":"THC_State","textValue":"ACTIVE"}]},
			{"serialNumber":"module","signals":[{"name":"PINV_EnergyCharged","value":0},{"name":"PINV_EnergyDischarged","value":123},{"name":"PINV_Qout","value":-42},{"name":"PINV_PllLocked","boolValue":false}]},
			{"serialNumber":"module","signals":[{"name":"POD_available_charge_power","value":7000},{"name":"POD_available_dischg_power","value":8570}]}]}}
			""";
		using RSA key = TestRsaKey.Create ();
		int configurations = 0, queries = 0;
		using var handler = new ScriptedHandler (async (request, _) =>
			{
				if (request.RequestUri!.AbsolutePath == "/api/login/Basic")
					return Text ("""{"token":"synthetic"}""");
				if (request.RequestUri.AbsolutePath == "/tedapi/din")
					return Text (DIN);
				var envelope = DecodeLegacyRequest (protocol, await request.Content!.ReadAsByteArrayAsync ());
				if (envelope.Config is not null)
					{
					configurations++;
					if (protocol == PowerwallLocalProtocol.Tedapi)
						return WrapLegacyResponse (protocol, new Legacy.MessageEnvelope { Config = new Legacy.ConfigType { Recv = new Legacy.PayloadConfigRecv { File = new Legacy.ConfigString { Text = configuration } } } });
					ByteString payload = new Signed.MessageEnvelope
						{
						Filestore = new Signed.FileStoreMessages { ReadFileResponse = new Signed.FileStoreAPIReadFileResponse { File = new Signed.FileStoreAPIFile { Blob = ByteString.CopyFromUtf8 (configuration) } } }
						}.ToByteString ();
					return Binary (protocol == PowerwallLocalProtocol.TedapiBearer
						? new Signed.AuthEnvelope { Payload = payload }.ToByteArray ()
						: new Signed.RoutableMessage { ProtobufMessageAsBytes = payload }.ToByteArray ());
					}
				Assert.That (envelope.Payload.Send.Payload.Text, Does.Contain ("DeviceControllerQuery"));
				queries++;
				return WrapLegacyResponse (protocol, new Legacy.MessageEnvelope { Payload = new Legacy.QueryType { Recv = new Legacy.PayloadString { Text = controller } } });
			});
		using var client = new PowerwallTedapiClient (new PowerwallOptions
			{
			Host = "powerwall.test",
			GatewayPassword = "label",
			Password = "customer",
			LocalProtocol = protocol,
			LocalSigningKey = key,
			CacheExpireSeconds = int.MaxValue
			}, handler);
		await client.AuthenticateAsync ();
		var status = JsonSerializer.Deserialize<SystemStatus> ((await client.PollAsync ("/api/system_status"))!)!;
		Assert.That (new[] { status.MaxChargePower, status.MaxDischargePower, status.MaxApparentPower, status.InverterNominalUsablePower }, Is.All.EqualTo (9200));
		Assert.That (status.NominalEnergyRemaining, Is.Zero);
		Assert.That (status.InstantaneousMaxChargePower, Is.EqualTo (7000));
		Assert.That (status.InstantaneousMaxDischargePower, Is.EqualTo (8570));
		Assert.That (status.AvailableBlocks, Is.EqualTo (1));
		Assert.That (status.BatteryBlocks![0].EnergyCharged, Is.Zero);
		Assert.That (status.BatteryBlocks[0].EnergyDischarged, Is.EqualTo (123));
		Assert.That (status.BatteryBlocks[0].ReactivePowerOut, Is.EqualTo (-42));
		var vitals = await client.VitalsAsync ();
		Assert.That (vitals![DIN + "/msa/1/module"]["PINV_PllLocked"], Is.False);
		Assert.That (vitals[DIN + "/msa/0/package"]["THC_State"], Is.EqualTo ("ACTIVE"));
		Assert.That (vitals[DIN + "/msa/2/module"]["POD_available_charge_power"], Is.EqualTo (7000));
		Assert.That (vitals[DIN + "/msa/2/module"]["POD_available_dischg_power"], Is.EqualTo (8570));
		await client.PollAsync ("/api/system_status");
		Assert.That (queries, Is.EqualTo (2));
		Assert.That (configurations, Is.EqualTo (1));
		await client.PollAsync ("/api/system_status", force: true);
		Assert.That (queries, Is.EqualTo (4));
		Assert.That (configurations, Is.EqualTo (2));
		}
	}
