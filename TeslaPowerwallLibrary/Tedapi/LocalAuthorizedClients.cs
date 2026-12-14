// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Security.Cryptography;

using Google.Protobuf;

using Wire = TeslaPowerwallLibrary.Tedapi.Protocol.Signed;

namespace TeslaPowerwallLibrary.Tedapi;

/// <summary>The gateway's current list of authorized clients.</summary>
public sealed class LocalAuthorizedClients
	{
	internal LocalAuthorizedClients (Wire.ListAuthorizedClientsResponse response, LocalSigningIdentity? identity)
		{
		Clients = Array.AsReadOnly (response.Clients.Select (client => new LocalAuthorizedClient (client, identity)).ToArray ());
		IsLineSwitchOffEnabled = response.EnableLineSwitchOff;
		}

	/// <summary>Client records in the order returned by the gateway.</summary>
	public IReadOnlyList<LocalAuthorizedClient> Clients { get; }
	/// <summary>The gateway's reported line-switch-off permission flag.</summary>
	public bool IsLineSwitchOffEnabled { get; }
	}

/// <summary>A paired gateway client and its reported authorization state.</summary>
public sealed class LocalAuthorizedClient
	{
	internal LocalAuthorizedClient (Wire.AuthorizedClientRecord client, LocalSigningIdentity? identity)
		{
		Fingerprint = FingerprintOf (client.PublicKey);
		AuthorizedByFingerprint = FingerprintOf (client.AuthorizedByPublicKey);
		MatchesSigningKey = client.PublicKey.IsEmpty ? null : identity?.Matches (client.PublicKey);
		ClientTypeCode = client.Type;
		KeyTypeCode = client.KeyType;
		StateCode = client.State;
		VerificationTypeCode = client.Verification;
		RoleCodes = Array.AsReadOnly (client.Roles.ToArray ());
		AddedAt = client.AddedTime?.ToDateTimeOffset ();
		Description = client.Description.Length > 0 ? client.Description : null;
		Identifier = client.Identifier.Length > 0 ? client.Identifier : null;
		}

	/// <summary>The full SHA-256 fingerprint of the public key bytes held by the gateway.</summary>
	public string? Fingerprint { get; }
	/// <summary>The fingerprint of the key that authorized this client, when reported.</summary>
	public string? AuthorizedByFingerprint { get; }
	/// <summary>Whether the key matches this connection's signing key, when a signing key is known.</summary>
	public bool? MatchesSigningKey { get; }
	/// <summary>The firmware's client type code.</summary>
	public int ClientTypeCode { get; }
	/// <summary>The firmware's key type code.</summary>
	public int KeyTypeCode { get; }
	/// <summary>The firmware's authorization state code.</summary>
	public int StateCode { get; }
	/// <summary>The firmware's verification method code.</summary>
	public int VerificationTypeCode { get; }
	/// <summary>The firmware's granted role codes.</summary>
	public IReadOnlyList<int> RoleCodes { get; }
	/// <summary>The time the gateway reports adding the record, when available.</summary>
	public DateTimeOffset? AddedAt { get; }
	/// <summary>The gateway's description for the client, when available.</summary>
	public string? Description { get; }
	/// <summary>The gateway's identifier for the client, when available.</summary>
	public string? Identifier { get; }

	internal static string? FingerprintOf (ByteString key)
		{
		if (key.IsEmpty)
			return null;

#if NETFRAMEWORK
		using SHA256 sha256 = SHA256.Create ();
		return BitConverter.ToString (sha256.ComputeHash (key.ToByteArray ())).Replace ("-", string.Empty).ToLowerInvariant ();
#else
		return Convert.ToHexStringLower (SHA256.HashData (key.Span));
#endif
		}
	}

// A paired gateway can list an RSA key in either canonical DER representation.
internal sealed class LocalSigningIdentity
	{
	private readonly ByteString _pkcs1;
	private readonly ByteString _subjectInfo;

	internal LocalSigningIdentity (RSA key)
		{
		byte[] pkcs1 = TedapiSigning.PublicKeyDer (key);
		_pkcs1 = ByteString.CopyFrom (pkcs1);
		_subjectInfo = ByteString.CopyFrom (TedapiSigning.PublicKeySubjectInfoDer (pkcs1));
		}

	internal bool Matches (ByteString key) => _pkcs1.Equals (key) || _subjectInfo.Equals (key);
	}
