// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Google.Protobuf;

using TeslaPowerwallLibrary.Local;

using Wire = TeslaPowerwallLibrary.Tedapi.Protocol.Signed;

namespace TeslaPowerwallLibrary.Tedapi;

public sealed partial class PowerwallTedapiClient
	{
	/// <summary>Reads connectivity and network interface status from the connected gateway.</summary>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>The reported Wi-Fi, Ethernet and cellular diagnostics.</returns>
	public async Task<LocalNetworkStatus> GetNetworkStatusAsync (CancellationToken cancellationToken = default)
		{
		using AsyncClientGate.Operation lifetime = await _lifetime.EnterAsync (exclusive: false, cancellationToken).ConfigureAwait (false);
		cancellationToken = lifetime.Token;
		await _gate.WaitAsync (cancellationToken).ConfigureAwait (false);
		try
			{
			EnsureConnected ();
			var request = GatewayReadEnvelope ();
			request.Common = new Wire.CommonMessages { NetworkingStatusRequest = new Wire.NetworkingStatusRequest () };
			var response = await ExchangeGatewayDiagnosticAsync (request, allowAuthenticationRetry: true, cancellationToken).ConfigureAwait (false);
			return new LocalNetworkStatus (response.Common?.NetworkingStatusResponse
				?? throw new PowerwallConnectionException ("The gateway did not return network status."));
			}
		finally { _gate.Release (); }
		}

	/// <summary>Reads the list of authorized clients directly from the connected gateway.</summary>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>The gateway's current list of paired keys and their authorization state.</returns>
	public async Task<LocalAuthorizedClients> GetAuthorizedClientsAsync (CancellationToken cancellationToken = default)
		{
		using AsyncClientGate.Operation lifetime = await _lifetime.EnterAsync (exclusive: false, cancellationToken).ConfigureAwait (false);
		cancellationToken = lifetime.Token;
		await _gate.WaitAsync (cancellationToken).ConfigureAwait (false);
		try
			{
			EnsureConnected ();
			var response = await ReadAuthorizedClientsCoreAsync (cancellationToken).ConfigureAwait (false);
			return new LocalAuthorizedClients (response, IsSigned ? new LocalSigningIdentity (_options.LocalSigningKey!) : null);
			}
		finally { _gate.Release (); }
		}

	/// <summary>Revokes the unique key with the specified fingerprint over signed LAN.</summary>
	/// <remarks>Requires AllowLocalControl and freshly reads the gateway list before issuing one removal. Re-enrollment is required to restore the client's access.</remarks>
	/// <param name="fingerprint">The full SHA-256 fingerprint from an authorized client record.</param>
	/// <param name="allowCurrentKey">Opts in to removing this connection's signing key, which closes the local session.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>True when the gateway acknowledges the removal, or false if there is no unique matching key.</returns>
	/// <exception cref="InvalidOperationException">The match is this connection's signing key and removal of that key was not enabled.</exception>
	public async Task<bool> RemoveAuthorizedClientAsync (string fingerprint, bool allowCurrentKey = false, CancellationToken cancellationToken = default)
		{
		if (fingerprint is null || fingerprint.Length != 64 || !fingerprint.All (static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
			throw new ArgumentException ("A full 64-character hexadecimal SHA-256 fingerprint is required.", nameof (fingerprint));

		using AsyncClientGate.Operation lifetime = await _lifetime.EnterAsync (exclusive: false, cancellationToken).ConfigureAwait (false);
		cancellationToken = lifetime.Token;
		RequireSignedControl ();
		await _gate.WaitAsync (cancellationToken).ConfigureAwait (false);
		try
			{
			EnsureConnected ();
			var list = await ReadAuthorizedClientsCoreAsync (cancellationToken).ConfigureAwait (false);
			var matches = list.Clients.Where (client => string.Equals (
				LocalAuthorizedClient.FingerprintOf (client.PublicKey), fingerprint, StringComparison.OrdinalIgnoreCase)).Take (2).ToArray ();
			if (matches.Length != 1)
				return false;

			ByteString target = matches[0].PublicKey;
			bool removingCurrentKey = new LocalSigningIdentity (_options.LocalSigningKey!).Matches (target);
			if (removingCurrentKey && !allowCurrentKey)
				throw new InvalidOperationException ("The selected client is this connection's signing key.");

			var request = CommandEnvelope ();
			request.Authorization = new Wire.AuthorizationMessages
				{
				RemoveAuthorizedClientRequest = new Wire.RemoveAuthorizedClientRequest { PublicKey = target }
				};
			try
				{
				var response = await ExchangeGatewayDiagnosticAsync (request, allowAuthenticationRetry: false, cancellationToken).ConfigureAwait (false);
				if (response.Authorization?.RemoveAuthorizedClientResponse is null)
					throw new PowerwallConnectionException ("The gateway did not acknowledge the key removal. Read the list before retrying.");
				return true;
				}
			finally
				{
				// A lost acknowledgement can leave the local signing key revoked as well.
				if (removingCurrentKey)
					_lifetime.Commit (ResetPrimarySession);
				}
			}
		finally { _gate.Release (); }
		}

	private async Task<Wire.ListAuthorizedClientsResponse> ReadAuthorizedClientsCoreAsync (CancellationToken cancellationToken)
		{
		var request = GatewayReadEnvelope ();
		request.Authorization = new Wire.AuthorizationMessages
			{
			ListAuthorizedClientsRequest = new Wire.ListAuthorizedClientsRequest ()
			};
		var response = await ExchangeGatewayDiagnosticAsync (request, allowAuthenticationRetry: true, cancellationToken).ConfigureAwait (false);
		return response.Authorization?.ListAuthorizedClientsResponse
			?? throw new PowerwallConnectionException ("The gateway did not return an authorized-client list.");
		}

	private Wire.MessageEnvelope GatewayReadEnvelope () => new ()
		{
		DeliveryChannel = Wire.DeliveryChannel.LocalHttps,
		Sender = new Wire.Participant { Local = 1 },
		Recipient = new Wire.Participant { Din = _din! }
		};

	private async Task<Wire.MessageEnvelope> ExchangeGatewayDiagnosticAsync (
		Wire.MessageEnvelope request, bool allowAuthenticationRetry, CancellationToken cancellationToken)
		{
		try
			{
			byte[] bytes = await ExchangeEnvelopeAsync (request.ToByteArray (), cancellationToken, allowAuthenticationRetry).ConfigureAwait (false);
			if (BareEnvelope)
				return Wire.MessageEnvelope.Parser.ParseFrom (bytes);

			var response = Wire.Message.Parser.ParseFrom (bytes).Message_
				?? throw new PowerwallConnectionException ("The gateway returned no diagnostic message.");
			if (response.Common?.ErrorResponse is not null)
				ValidateEnvelope (response.ToByteArray ());
			return response;
			}
		catch (InvalidProtocolBufferException exception)
			{
			throw new PowerwallConnectionException ("The gateway returned a malformed TEDAPI diagnostic response.", exception);
			}
		}
	}
