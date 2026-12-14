// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

using Google.Protobuf;

using TeslaPowerwallLibrary.Local;
using TeslaPowerwallLibrary.Tedapi;

using Wire = TeslaPowerwallLibrary.Tedapi.Protocol.Signed;

namespace TeslaPowerwallLibrary.Tests;

public sealed partial class TedapiTests
	{
	[TestCase (PowerwallLocalProtocol.Tedapi)]
	[TestCase (PowerwallLocalProtocol.TedapiBearer)]
	[TestCase (PowerwallLocalProtocol.TedapiSigned)]
	public async Task NetworkAndClientListUseTheReadEnvelopeAcrossTransports (PowerwallLocalProtocol protocol)
		{
		using RSA signingKey = TestRsaKey.Create ();
		ByteString currentKey = ByteString.CopyFrom (TedapiSigning.PublicKeySubjectInfoDer (TedapiSigning.PublicKeyDer (signingKey)));
		var stamp = new DateTimeOffset (2026, 11, 14, 12, 30, 0, TimeSpan.Zero);
		int reads = 0;
		using var handler = new ScriptedHandler (async (request, _) =>
			{
				if (DiagnosticLoginOrIdentity (request) is { } authentication)
					return authentication;

				var envelope = await ReadDiagnosticRequestAsync (request, protocol);
				Assert.That (envelope.Sender.Local, Is.EqualTo (1));
				Assert.That (envelope.DeliveryChannel, Is.EqualTo (Wire.DeliveryChannel.LocalHttps));
				Assert.That (envelope.Recipient.Din, Is.EqualTo (DIN));
				if (++reads == 1)
					{
					Assert.That (envelope.Common.NetworkingStatusRequest, Is.Not.Null);
					// Field 2 carries a password in the vendor schema. Retain it only as an unknown wire field.
					var wifiStatus = Wire.WifiStatus.Parser.ParseFrom (new byte[] { 10, 3, 108, 97, 98, 18, 6, 115, 101, 99, 114, 101, 116, 24, 3 });
					return DiagnosticReply (protocol, new Wire.MessageEnvelope
						{
						Common = new Wire.CommonMessages
							{
							NetworkingStatusResponse = new Wire.NetworkingStatusResponse
								{
								WifiConfig = wifiStatus,
								Wifi = new Wire.NetworkInterface
									{
									Enabled = true, ActiveRoute = true, DeviceState = 6, DeviceStateReason = 101,
									MacAddress = ByteString.CopyFrom ([2, 17, 34, 51, 68, 85]),
									Ipv4Config = new Wire.NetworkIpv4
										{
										DhcpEnabled = true, Address = 0xC000020A, SubnetMask = 0xFFFFFF00, Gateway = 0xC0000201,
										Dns = { 0u, 0xC0000235u }
										},
									ConnectivityStatus = new Wire.NetworkConnectivity
										{
										ConnectedPhysical = true, ConnectedInternet = true,
										Rssi = new Wire.NetworkRssi { Value = -41, SignalStrengthPercent = 0 }, Snr = 25
										}
									},
								Eth = new Wire.NetworkInterface ()
								}
							}
						});
					}

				Assert.That (envelope.Authorization.ListAuthorizedClientsRequest, Is.Not.Null);
				return DiagnosticReply (protocol, new Wire.MessageEnvelope
					{
					Authorization = new Wire.AuthorizationMessages
						{
						ListAuthorizedClientsResponse = new Wire.ListAuthorizedClientsResponse
							{
							EnableLineSwitchOff = true,
							Clients = { new Wire.AuthorizedClientRecord { PublicKey = currentKey, Description = "Fixture key", State = 3,
								KeyType = 1, AddedTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset (stamp), Roles = { 1 } } }
							}
						}
					});
			});
		using var client = DiagnosticClient (protocol, signingKey, handler);
		await client.AuthenticateAsync ();

		LocalNetworkStatus network = await client.GetNetworkStatusAsync ();
		Assert.That (network.WiFiSsid, Is.EqualTo ("lab"));
		Assert.That (network.WiFi!.IsDefaultRoute, Is.True);
		Assert.That (network.WiFi.IPv4!.Address, Is.EqualTo ("192.0.2.10"));
		Assert.That (network.WiFi.IPv4.Gateway, Is.EqualTo ("192.0.2.1"));
		Assert.That (network.WiFi.IPv4.DnsServers.Single (), Is.EqualTo ("192.0.2.53"));
		Assert.That (network.WiFi.SignalStrengthDbm, Is.EqualTo (-41));
		Assert.That (network.WiFi.SignalStrengthPercent, Is.Zero);
		Assert.That (network.WiFi.SignalToNoiseRatioDb, Is.EqualTo (25));
		Assert.That (network.WiFi.MacAddress, Is.EqualTo ("02:11:22:33:44:55"));
		Assert.That (network.WiFi.DeviceStateReasonCode, Is.EqualTo (101));
		Assert.That (network.Ethernet!.HasPhysicalConnection, Is.Null);
		Assert.That (network.Cellular, Is.Null);
		Assert.That (JsonSerializer.Serialize (network), Does.Not.Contain ("secret"));

		LocalAuthorizedClients listing = await client.GetAuthorizedClientsAsync ();
		LocalAuthorizedClient paired = listing.Clients.Single ();
		Assert.That (paired.Fingerprint, Is.EqualTo (LocalAuthorizedClient.FingerprintOf (currentKey)));
		Assert.That (paired.MatchesSigningKey, Is.EqualTo (protocol == PowerwallLocalProtocol.TedapiSigned ? true : (bool?)null));
		Assert.That (paired.AddedAt, Is.EqualTo (stamp));
		Assert.That (paired.StateCode, Is.EqualTo (3));
		Assert.That (paired.RoleCodes.Single (), Is.EqualTo (1));
		Assert.That (listing.IsLineSwitchOffEnabled, Is.True);
		Assert.That (reads, Is.EqualTo (2));
		}

	[TestCase (false, false)]
	[TestCase (true, false)]
	[TestCase (false, true)]
	public async Task SignedRemovalUsesFreshUniqueKeyAndNeverReplaysAWrite (bool rejectWrite, bool duplicate)
		{
		using RSA key = TestRsaKey.Create ();
		var publicKey = ByteString.CopyFromUtf8 ("test public key fingerprint input");
		var list = new Wire.ListAuthorizedClientsResponse
			{
			Clients = { new Wire.AuthorizedClientRecord { PublicKey = publicKey } }
			};
		if (duplicate)
			list.Clients.Add (new Wire.AuthorizedClientRecord { PublicKey = publicKey });
		int reads = 0, writes = 0;
		using var handler = new ScriptedHandler (async (request, _) =>
			{
				if (DiagnosticLoginOrIdentity (request) is { } authentication)
					return authentication;

				var envelope = await ReadDiagnosticRequestAsync (request, PowerwallLocalProtocol.TedapiSigned);
				if (envelope.Authorization.ListAuthorizedClientsRequest is not null)
					{
					reads++;
					Assert.That (envelope.DeliveryChannel, Is.EqualTo (Wire.DeliveryChannel.LocalHttps));
					return DiagnosticReply (PowerwallLocalProtocol.TedapiSigned, new Wire.MessageEnvelope
						{
						Authorization = new Wire.AuthorizationMessages { ListAuthorizedClientsResponse = list }
						});
					}

				writes++;
				Assert.That (envelope.Sender.AuthorizedClient, Is.EqualTo (1));
				Assert.That (envelope.DeliveryChannel, Is.EqualTo (Wire.DeliveryChannel.HermesCommand));
				Assert.That (envelope.Authorization.RemoveAuthorizedClientRequest.PublicKey, Is.EqualTo (publicKey));
				if (rejectWrite)
					return new HttpResponseMessage (HttpStatusCode.Unauthorized);
				return DiagnosticReply (PowerwallLocalProtocol.TedapiSigned, new Wire.MessageEnvelope
					{
					Authorization = new Wire.AuthorizationMessages { RemoveAuthorizedClientResponse = new Wire.RemoveAuthorizedClientResponse () }
					});
			});
		using var client = DiagnosticClient (PowerwallLocalProtocol.TedapiSigned, key, handler, allowControl: true);
		await client.AuthenticateAsync ();
		var listed = await client.GetAuthorizedClientsAsync ();

		if (rejectWrite)
			await Assert.ThatAsync (() => client.RemoveAuthorizedClientAsync (listed.Clients[0].Fingerprint!),
				Throws.InstanceOf<PowerwallConnectionException> ());
		else
			Assert.That (await client.RemoveAuthorizedClientAsync (listed.Clients[0].Fingerprint!), Is.EqualTo (!duplicate));

		Assert.That (reads, Is.EqualTo (2));
		Assert.That (writes, Is.EqualTo (duplicate ? 0 : 1));
		Assert.That (handler.Count, Is.EqualTo (duplicate ? 4 : 5));
		}

	[TestCase (false)]
	[TestCase (true)]
	public async Task CurrentKeyInAlternateDerFormatRequiresOptInAndDisconnectsWhenRemoved (bool allowCurrentKey)
		{
		using RSA signingKey = TestRsaKey.Create ();
		ByteString currentKey = ByteString.CopyFrom (TedapiSigning.PublicKeySubjectInfoDer (TedapiSigning.PublicKeyDer (signingKey)));
		using var handler = new ScriptedHandler (async (request, _) =>
			{
				if (DiagnosticLoginOrIdentity (request) is { } authentication)
					return authentication;

				var envelope = await ReadDiagnosticRequestAsync (request, PowerwallLocalProtocol.TedapiSigned);
				if (envelope.Authorization.RemoveAuthorizedClientRequest is { } remove)
					{
					Assert.That (allowCurrentKey, Is.True);
					Assert.That (remove.PublicKey, Is.EqualTo (currentKey));
					return DiagnosticReply (PowerwallLocalProtocol.TedapiSigned, new Wire.MessageEnvelope
						{
						Authorization = new Wire.AuthorizationMessages { RemoveAuthorizedClientResponse = new Wire.RemoveAuthorizedClientResponse () }
						});
					}

				Assert.That (envelope.Authorization.ListAuthorizedClientsRequest, Is.Not.Null);
				return DiagnosticReply (PowerwallLocalProtocol.TedapiSigned, new Wire.MessageEnvelope
					{
					Authorization = new Wire.AuthorizationMessages
						{
						ListAuthorizedClientsResponse = new Wire.ListAuthorizedClientsResponse
							{
							Clients = { new Wire.AuthorizedClientRecord { PublicKey = currentKey } }
							}
						}
					});
			});
		using var client = DiagnosticClient (PowerwallLocalProtocol.TedapiSigned, signingKey, handler, allowControl: true);
		await client.AuthenticateAsync ();

		string fingerprint = LocalAuthorizedClient.FingerprintOf (currentKey)!;
		if (allowCurrentKey)
			{
			Assert.That (await client.RemoveAuthorizedClientAsync (fingerprint, allowCurrentKey: true), Is.True);
			Assert.That (client.DeviceIdentificationNumber, Is.Null);
			}
		else
			{
			await Assert.ThatAsync (() => client.RemoveAuthorizedClientAsync (fingerprint), Throws.TypeOf<InvalidOperationException> ());
			Assert.That (client.DeviceIdentificationNumber, Is.EqualTo (DIN));
			}
		Assert.That (handler.Count, Is.EqualTo (allowCurrentKey ? 4 : 3));
		}

	private static PowerwallTedapiClient DiagnosticClient (PowerwallLocalProtocol protocol, RSA key, HttpMessageHandler handler, bool allowControl = false) =>
		new (Options () with { LocalProtocol = protocol, Password = "fixture", LocalSigningKey = key, AllowLocalControl = allowControl }, handler);

	private static HttpResponseMessage? DiagnosticLoginOrIdentity (HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
		{
		"/api/login/Basic" => Text ("""{"token":"fixture-token"}"""),
		"/tedapi/din" => Text (DIN),
		_ => null
		};

	private static async Task<Wire.MessageEnvelope> ReadDiagnosticRequestAsync (HttpRequestMessage request, PowerwallLocalProtocol protocol)
		{
		byte[] bytes = await request.Content!.ReadAsByteArrayAsync ();
		return protocol switch
			{
			PowerwallLocalProtocol.Tedapi => Wire.Message.Parser.ParseFrom (bytes).Message_,
			PowerwallLocalProtocol.TedapiBearer => Wire.MessageEnvelope.Parser.ParseFrom (Wire.AuthEnvelope.Parser.ParseFrom (bytes).Payload),
			_ => Wire.MessageEnvelope.Parser.ParseFrom (Wire.RoutableMessage.Parser.ParseFrom (bytes).ProtobufMessageAsBytes)
			};
		}

	private static HttpResponseMessage DiagnosticReply (PowerwallLocalProtocol protocol, Wire.MessageEnvelope reply) => Binary (protocol switch
		{
		PowerwallLocalProtocol.Tedapi => new Wire.Message { Message_ = reply }.ToByteArray (),
		PowerwallLocalProtocol.TedapiBearer => new Wire.AuthEnvelope { Payload = reply.ToByteString () }.ToByteArray (),
		_ => new Wire.RoutableMessage { ProtobufMessageAsBytes = reply.ToByteString () }.ToByteArray ()
		});
	}
