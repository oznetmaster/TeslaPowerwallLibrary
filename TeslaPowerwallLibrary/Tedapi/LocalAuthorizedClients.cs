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
	/// <value>A read-only list of authorized clients.</value>
	public IReadOnlyList<LocalAuthorizedClient> Clients { get; }
	/// <summary>The gateway's reported line-switch-off permission flag.</summary>
	/// <value><see langword="true"/> when the gateway permits switching the line off.</value>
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
	/// <value>A lowercase hexadecimal SHA-256 fingerprint, or <see langword="null"/> when the record lacks a public key.</value>
	public string? Fingerprint { get; }
	/// <summary>The fingerprint of the key that authorized this client, when reported.</summary>
	/// <value>A lowercase hexadecimal SHA-256 fingerprint, or <see langword="null"/> when the gateway omits the authorizing key.</value>
	public string? AuthorizedByFingerprint { get; }
	/// <summary>Whether the key matches this connection's signing key, when a signing key is known.</summary>
	/// <value><see langword="true"/> for the current signing key, <see langword="false"/> for a different key, or <see langword="null"/> when either key is unavailable.</value>
	public bool? MatchesSigningKey { get; }
	/// <summary>The firmware's client type code.</summary>
	/// <value>The numeric client type returned by the gateway.</value>
	public int ClientTypeCode { get; }
	/// <summary>The firmware's key type code.</summary>
	/// <value>The numeric key type returned by the gateway.</value>
	public int KeyTypeCode { get; }
	/// <summary>The firmware's authorization state code.</summary>
	/// <value>The numeric authorization state returned by the gateway.</value>
	public int StateCode { get; }
	/// <summary>The firmware's verification method code.</summary>
	/// <value>The numeric verification method returned by the gateway.</value>
	public int VerificationTypeCode { get; }
	/// <summary>The firmware's granted role codes.</summary>
	/// <value>A read-only list of numeric role codes.</value>
	public IReadOnlyList<int> RoleCodes { get; }
	/// <summary>The time the gateway reports adding the record, when available.</summary>
	/// <value>The reported time and offset, or <see langword="null"/> when the timestamp is absent.</value>
	public DateTimeOffset? AddedAt { get; }
	/// <summary>The gateway's description for the client, when available.</summary>
	/// <value>The nonempty description, or <see langword="null"/> when absent.</value>
	public string? Description { get; }
	/// <summary>The gateway's identifier for the client, when available.</summary>
	/// <value>The nonempty identifier, or <see langword="null"/> when absent.</value>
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
