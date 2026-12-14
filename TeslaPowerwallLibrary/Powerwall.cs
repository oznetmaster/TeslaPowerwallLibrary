// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Security.Cryptography;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;



using TeslaPowerwallLibrary.Cloud;
using TeslaPowerwallLibrary.FleetApi;
using TeslaPowerwallLibrary.Local;
using TeslaPowerwallLibrary.Models;
using TeslaPowerwallLibrary.Tedapi;

namespace TeslaPowerwallLibrary;

/// <summary>
/// High-level, async-first client representing a Tesla™ Energy Gateway Powerwall™ device.
/// This is the primary entry point of the library and delegates to a mode-specific
/// <see cref="PowerwallClientBase"/> implementation for local, Owner, or Fleet access.
/// </summary>
/// <remarks>
/// This type is an idiomatic .NET adaptation of the Python <c>pypowerwall</c> <c>Powerwall</c> class.
/// Construct an instance with <see cref="PowerwallOptions"/> and call <see cref="ConnectAsync"/> before
/// invoking any data methods.
/// Independent reads may overlap after connection. Authentication, site changes, controls and reconnects
/// are coordinated by the selected backend; classic and TEDAPI transports retain request serialization.
/// Use one client per credential set. Configure options before use and coordinate caller mutations of
/// returned models. Token callbacks must not synchronously wait for another operation on this client.
/// Disposal cancels admitted calls and defers owned-resource cleanup until those calls drain.
/// </remarks>
public sealed class Powerwall : IDisposable
	{
	private readonly ILogger _log;

	/// <summary>Gets the valid <c>kind</c> values accepted by <see cref="GetHistoryAsync"/>.</summary>
	/// <value>The valid <c>kind</c> values accepted by <see cref="GetHistoryAsync"/>.</value>
	public static IReadOnlyList<string> HistoryKinds
		{
		get;
		} =
		["power", "energy", "backup", "self_consumption"];

	/// <summary>Gets the valid <c>kind</c> values accepted by <see cref="GetCalendarHistoryAsync"/>.</summary>
	/// <value>The valid <c>kind</c> values accepted by <see cref="GetCalendarHistoryAsync"/>.</value>
	public static IReadOnlyList<string> CalendarHistoryKinds
		{
		get;
		} =
		["power", "soe", "energy", "backup", "self_consumption", "time_of_use_energy", "savings"];

	/// <summary>Gets the valid <c>period</c> values accepted by the energy-history methods.</summary>
	/// <value>The valid <c>period</c> values accepted by the energy-history methods.</value>
	public static IReadOnlyList<string> HistoryPeriods
		{
		get;
		} =
		["day", "week", "month", "year", "lifetime"];

	/// <summary>Gets the default <c>period</c> applied by the energy-history methods when the caller does not specify one.</summary>
	public const string DEFAULT_HISTORY_PERIOD = "day";

	private static readonly HashSet<string> _historyKinds = new (HistoryKinds, StringComparer.Ordinal);

	private static readonly HashSet<string> _calendarHistoryKinds = new (CalendarHistoryKinds, StringComparer.Ordinal);

	private static readonly HashSet<string> _historyPeriods = new (HistoryPeriods, StringComparer.Ordinal);

	private readonly PowerwallOptions _options;
	private PowerwallClientBase? _client;
	private readonly AsyncClientGate _lifetime = new (typeof (Powerwall));
	private int _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="Powerwall"/> class.
	/// </summary>
	/// <param name="options">Connection and behavior options.</param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
	/// <exception cref="PowerwallInvalidConfigurationException">Thrown when the supplied options fail validation.</exception>
	public Powerwall (PowerwallOptions options)
		{
		_log = options?.Logger ?? NullLogger.Instance;
		_options = options ?? throw new ArgumentNullException (nameof (options));

		Mode = ResolveMode (options);
		ValidateConfiguration ();
		}

	/// <summary>Gets the resolved connection mode for this instance.</summary>
	/// <value>The resolved connection mode for this instance.</value>
	public PowerwallMode Mode
		{
		get; private set;
		}

	/// <summary>
	/// Gets the customer email associated with this connection: the account used for cloud/FleetAPI
	/// authentication and cloud token cache lookups, or the account label configured for local mode. Mirrors
	/// the upstream <c>pypowerwall</c> <c>self.email</c> attribute, letting callers display which account is
	/// currently active even though the token cache can hold entries for many different accounts.
	/// </summary>
	/// <value>
	/// The customer email associated with this connection: the account used for cloud/FleetAPI
	/// authentication and cloud token cache lookups, or the account label configured for local mode. Mirrors
	/// the upstream <c>pypowerwall</c> <c>self.email</c> attribute, letting callers display which account is
	/// currently active even though the token cache can hold entries for many different accounts.
	/// </value>
	public string Email => _client?.Email ?? _options.Email;

	/// <summary>
	/// Determines whether the library has cloud tokens persisted for the specified account, so callers can
	/// decide whether a first-time interactive login is required. Tokens are cached internally after the first
	/// successful cloud connect and reused automatically thereafter.
	/// </summary>
	/// <param name="email">The customer email the cached tokens are keyed by.</param>
	/// <param name="authPath">
	/// The token cache directory or file. When empty, the per-user default location is used, matching the
	/// default used when connecting.
	/// </param>
	/// <returns><see langword="true"/> when a usable cached token exists; otherwise <see langword="false"/>.</returns>
	public static bool HasStoredCloudTokens (string email, string authPath = "") =>
		new TeslaCloudTokenCache (authPath, email).Load ().HasToken;

	/// <summary>
	/// Gets the full path of the library-managed cloud token cache file for the specified account, for
	/// diagnostics or display.
	/// </summary>
	/// <param name="email">The customer email the cache entry is keyed by.</param>
	/// <param name="authPath">The token cache directory or file; when empty, the per-user default is used.</param>
	/// <returns>The resolved cache file path.</returns>
	public static string GetCloudTokenCachePath (string email, string authPath = "") =>
		new TeslaCloudTokenCache (authPath, email).FilePath;

	/// <summary>
	/// Reads the cloud tokens the library persisted for the specified account, so callers can display them
	/// even when not connected. This is the offline counterpart to <see cref="CloudAccessToken"/> and
	/// <see cref="CloudRefreshToken"/>, which reflect the live tokens of an active connection.
	/// </summary>
	/// <param name="email">The customer email the cached tokens are keyed by.</param>
	/// <param name="accessToken">When this method returns, the cached access token, or <see langword="null"/>.</param>
	/// <param name="refreshToken">When this method returns, the cached refresh token, or <see langword="null"/>.</param>
	/// <param name="authPath">The token cache directory or file; when empty, the per-user default is used.</param>
	/// <returns><see langword="true"/> when at least one token was found; otherwise <see langword="false"/>.</returns>
	public static bool TryGetStoredCloudTokens (string email, out string? accessToken, out string? refreshToken, string authPath = "")
		{
		CloudTokenCacheEntry entry = new TeslaCloudTokenCache (authPath, email).Load ();
		accessToken = entry.AccessToken;
		refreshToken = entry.RefreshToken;
		return entry.HasToken;
		}

	/// <summary>
	/// Removes any cloud tokens and remembered site the library persisted for the specified account. Use this
	/// to sign a user out so the next cloud connect requires a fresh login.
	/// </summary>
	/// <param name="email">The customer email whose cached entry should be cleared.</param>
	/// <param name="authPath">The token cache directory or file; when empty, the per-user default is used.</param>
	public static void ClearStoredCloudTokens (string email, string authPath = "")
		{
		var cache = new TeslaCloudTokenCache (authPath, email);
		cache.SaveTokens (null, null);
		cache.SaveSite (null);
		}

	/// <summary>
	/// Determines whether the library has FleetAPI tokens persisted for the specified account, so callers can
	/// decide whether a fresh refresh token is required. Tokens are cached internally after the first
	/// successful FleetAPI connect and reused automatically thereafter.
	/// </summary>
	/// <param name="email">The customer email the cached tokens are keyed by.</param>
	/// <param name="authPath">
	/// The token cache directory or file. When empty, the per-user default location is used, matching the
	/// default used when connecting.
	/// </param>
	/// <returns><see langword="true"/> when a usable cached token exists; otherwise <see langword="false"/>.</returns>
	public static bool HasStoredFleetApiTokens (string email, string authPath = "") =>
		new TeslaFleetApiTokenCache (authPath, email).Load ().HasToken;

	/// <summary>
	/// Gets the full path of the library-managed FleetAPI token cache file for the specified account, for
	/// diagnostics or display.
	/// </summary>
	/// <param name="email">The customer email the cache entry is keyed by.</param>
	/// <param name="authPath">The token cache directory or file; when empty, the per-user default is used.</param>
	/// <returns>The resolved cache file path.</returns>
	public static string GetFleetApiTokenCachePath (string email, string authPath = "") =>
		new TeslaFleetApiTokenCache (authPath, email).FilePath;

	/// <summary>
	/// Reads the FleetAPI tokens the library persisted for the specified account, so callers can display them
	/// even when not connected. This is the offline counterpart to <see cref="FleetApiAccessToken"/> and
	/// <see cref="FleetApiRefreshToken"/>, which reflect the live tokens of an active connection.
	/// </summary>
	/// <param name="email">The customer email the cached tokens are keyed by.</param>
	/// <param name="accessToken">When this method returns, the cached access token, or <see langword="null"/>.</param>
	/// <param name="refreshToken">When this method returns, the cached refresh token, or <see langword="null"/>.</param>
	/// <param name="authPath">The token cache directory or file; when empty, the per-user default is used.</param>
	/// <returns><see langword="true"/> when at least one token was found; otherwise <see langword="false"/>.</returns>
	public static bool TryGetStoredFleetApiTokens (string email, out string? accessToken, out string? refreshToken, string authPath = "")
		{
		FleetApiTokenCacheEntry entry = new TeslaFleetApiTokenCache (authPath, email).Load ();
		accessToken = entry.AccessToken;
		refreshToken = entry.RefreshToken;
		return entry.HasToken;
		}

	/// <summary>
	/// Removes any FleetAPI tokens and remembered site the library persisted for the specified account. Use
	/// this to sign a user out so the next FleetAPI connect requires a fresh refresh token.
	/// </summary>
	/// <param name="email">The customer email whose cached entry should be cleared.</param>
	/// <param name="authPath">The token cache directory or file; when empty, the per-user default is used.</param>
	public static void ClearStoredFleetApiTokens (string email, string authPath = "")
		{
		var cache = new TeslaFleetApiTokenCache (authPath, email);
		cache.SaveTokens (null, null, null);
		cache.SaveSite (null);
		}

	/// <summary>Gets a value indicating whether a backend client has been connected.</summary>
	/// <value>A value indicating whether a backend client has been connected.</value>
	public bool IsClientConnected => !_lifetime.IsStopped && Volatile.Read (ref _client) is not null;

	/// <summary>
	/// Raised in cloud mode after the underlying Tesla connection refreshes its OAuth tokens. Firing depends
	/// on whether <see cref="PowerwallOptions.AccessToken"/> was supplied (either explicitly, or because the
	/// library's own token cache already had one) when the connection was established: when one was, every
	/// refresh is reported in full, including the current <see cref="CloudTokensRefreshedEventArgs.AccessToken"/>;
	/// when none was (a pure refresh-token bootstrap), a refresh is only reported when Tesla also rotated the
	/// refresh token, and <see cref="CloudTokensRefreshedEventArgs.AccessToken"/> is <see langword="null"/> in
	/// that case since the caller never tracked an access token to begin with. Long-running callers -
	/// especially those using <see cref="PowerwallOptions.NoCloudTokenPersistence"/> - should persist
	/// <see cref="CloudTokensRefreshedEventArgs.RefreshToken"/> so it can be reused on a later run. Raised on
	/// the thread that triggered the refresh, which may be a background polling thread; handlers must be
	/// thread-safe and non-blocking. Subscribed before the initial <see cref="ConnectAsync"/> authenticates, so
	/// a refresh occurring during that first connect is not missed.
	/// </summary>
	public event EventHandler<CloudTokensRefreshedEventArgs>? CloudTokensRefreshed;

	/// <summary>
	/// Gets the current Tesla Owners API access token in cloud mode (updated after any refresh), or
	/// <see langword="null"/> when not connected in cloud mode.
	/// </summary>
	/// <value>
	/// The current Tesla Owners API access token in cloud mode (updated after any refresh), or
	/// <see langword="null"/> when not connected in cloud mode.
	/// </value>
	public string? CloudAccessToken => (_client as PowerwallCloudClient)?.CurrentAccessToken;

	/// <summary>
	/// Gets the current Tesla Owners API refresh token in cloud mode (updated after any rotation), or
	/// <see langword="null"/> when not connected in cloud mode.
	/// </summary>
	/// <value>
	/// The current Tesla Owners API refresh token in cloud mode (updated after any rotation), or
	/// <see langword="null"/> when not connected in cloud mode.
	/// </value>
	public string? CloudRefreshToken => (_client as PowerwallCloudClient)?.CurrentRefreshToken;

	/// <summary>
	/// Gets the Tesla energy site identifier the active cloud connection resolved to (either the caller's
	/// requested site or the library-remembered/default one), or <see langword="null"/> when not connected
	/// in cloud mode.
	/// </summary>
	/// <value>
	/// The Tesla energy site identifier the active cloud connection resolved to (either the caller's
	/// requested site or the library-remembered/default one), or <see langword="null"/> when not connected
	/// in cloud mode.
	/// </value>
	public string? CloudSiteId => (_client as PowerwallCloudClient)?.SiteId;

	/// <summary>Gets the configured local hostname or IP authority, or null for a cloud connection.</summary>
	/// <remarks>The hostname is retained across DHCP changes. Use <see cref="PowerwallDiscovery.ResolveAsync"/>
	/// to resolve its current addresses; these are candidates, not proof of the active socket's remote address.</remarks>
	/// <value>The configured local hostname or IP authority, or null for a cloud connection.</value>
	public string? LocalHost => Mode == PowerwallMode.Local ? _options.Host : null;

	/// <summary>Gets the authenticated TEDAPI device identifier without issuing a request; null for other transports or before connection.</summary>
	/// <value>The authenticated TEDAPI device identifier without issuing a request; null for other transports or before connection.</value>
	public string? LocalDeviceIdentificationNumber => (_client as PowerwallTedapiClient)?.DeviceIdentificationNumber;

	/// <summary>Whether supported local reads currently use the configured setup-network fallback.</summary>
	/// <remarks>False for other transports or before connection. This indicates routing, not the success of the latest read.</remarks>
	/// <value>Whether supported local reads currently use the configured setup-network fallback.</value>
	public bool IsUsingLocalReadFallback => (_client as PowerwallTedapiClient)?.IsUsingLocalReadFallback ?? false;


	/// <summary>
	/// Raised in FleetAPI mode after the underlying Tesla connection refreshes its OAuth tokens. The library
	/// persists the current tokens to its own cache automatically (unless
	/// <see cref="PowerwallOptions.NoFleetApiTokenPersistence"/> is <see langword="true"/>), so this event is
	/// primarily useful for diagnostics or when the caller has opted out of library-owned persistence. Firing
	/// depends on whether <see cref="PowerwallOptions.FleetApiAccessToken"/> was supplied when the connection
	/// was established: when one was, every refresh is reported in full, including the current
	/// <see cref="FleetApiTokensRefreshedEventArgs.AccessToken"/>; when none was (a pure refresh-token
	/// bootstrap), a refresh is only reported when Tesla also rotated the refresh token, and
	/// <see cref="FleetApiTokensRefreshedEventArgs.AccessToken"/> is <see langword="null"/> in that case since
	/// the caller never tracked an access token to begin with. Raised on the thread that triggered the
	/// refresh, which may be a background polling thread; handlers must be thread-safe and non-blocking.
	/// Subscribed before the initial <see cref="ConnectAsync"/> authenticates, so a refresh occurring during
	/// that first connect is not missed.
	/// </summary>
	public event EventHandler<FleetApiTokensRefreshedEventArgs>? FleetApiTokensRefreshed;

	/// <summary>
	/// Gets the current Tesla FleetAPI access token (updated after any refresh), or <see langword="null"/>
	/// when not connected in FleetAPI mode.
	/// </summary>
	/// <value>
	/// The current Tesla FleetAPI access token (updated after any refresh), or <see langword="null"/>
	/// when not connected in FleetAPI mode.
	/// </value>
	public string? FleetApiAccessToken => (_client as PowerwallFleetApiClient)?.CurrentAccessToken;

	/// <summary>
	/// Gets the current Tesla FleetAPI refresh token (updated after any rotation), or <see langword="null"/>
	/// when not connected in FleetAPI mode.
	/// </summary>
	/// <value>
	/// The current Tesla FleetAPI refresh token (updated after any rotation), or <see langword="null"/>
	/// when not connected in FleetAPI mode.
	/// </value>
	public string? FleetApiRefreshToken => (_client as PowerwallFleetApiClient)?.CurrentRefreshToken;

	/// <summary>
	/// Gets the Tesla energy site identifier the active FleetAPI connection resolved to (either the caller's
	/// requested site or the library-resolved default one), or <see langword="null"/> when not connected in
	/// FleetAPI mode.
	/// </summary>
	/// <value>
	/// The Tesla energy site identifier the active FleetAPI connection resolved to (either the caller's
	/// requested site or the library-resolved default one), or <see langword="null"/> when not connected in
	/// FleetAPI mode.
	/// </value>
	public string? FleetApiSiteId => (_client as PowerwallFleetApiClient)?.SiteId;

	/// <summary>
	/// Establishes a connection to the Tesla Energy Gateway using the configured mode.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns><see langword="true"/> when the connection succeeds; otherwise <see langword="false"/>.</returns>
	/// <exception cref="PowerwallInvalidConfigurationException">Thrown when the mode cannot be determined.</exception>
	public async Task<bool> ConnectAsync (CancellationToken cancellationToken = default)
		{
		using AsyncClientGate.Operation lifetime = await _lifetime.EnterAsync (exclusive: true, cancellationToken).ConfigureAwait (false);
		cancellationToken = lifetime.Token;
		if (Volatile.Read (ref _client) is { } connected)
			{
			try
				{
				await connected.AuthenticateAsync (cancellationToken).ConfigureAwait (false);
				_lifetime.CheckRunning ();
				return true;
				}
			catch (PowerwallCloudNoTeslaAuthFileException) { throw; }
			catch (PowerwallFleetApiNoTeslaAuthFileException) { throw; }
			catch (PowerwallException) { return false; }
			}
		PowerwallClientBase? created = null;
		try
			{
			switch (Mode)
				{
				case PowerwallMode.Local:
					PowerwallClientBase localClient = _options.LocalProtocol != PowerwallLocalProtocol.Gateway
						? new PowerwallTedapiClient (_options)
						: new PowerwallLocalClient (_options);
					created = localClient;
					try
						{
						await localClient.AuthenticateAsync (cancellationToken).ConfigureAwait (false);
						}
					catch (Exception exc) when (exc is PowerwallException)
						{
						LibraryLog.FailedToConnectUsingLocalMode (_log, exc.Message);
						((IDisposable)localClient).Dispose ();
						return false;
						}

					_lifetime.Commit (() => Volatile.Write (ref _client, localClient));
					return true;

				case PowerwallMode.Cloud:
					var cloudClient = new PowerwallCloudClient (
						_options.Email,
						_options.CacheExpireSeconds,
						_options.Timeout,
						_options.AccessToken,
						_options.RefreshToken,
						_options.SiteId,
						_options.AuthPath,
						_options.NoCloudTokenPersistence, _log);
					created = cloudClient;

					// Subscribe before authenticating: a refresh-token rotation can occur during the initial
					// bootstrap refresh (when only a refresh token was supplied) or while resolving the site, and
					// must reach the caller even if the connection attempt subsequently fails for an unrelated
					// reason (for example no sites found).
					cloudClient.TokensRefreshed += OnCloudTokensRefreshed;
					try
						{
						await cloudClient.AuthenticateAsync (cancellationToken).ConfigureAwait (false);
						}
					catch (PowerwallCloudNoTeslaAuthFileException)
						{
						// Missing or unusable tokens are a configuration problem the caller must fix (run setup),
						// so surface it rather than reporting a transient connection failure.
						cloudClient.TokensRefreshed -= OnCloudTokensRefreshed;
						cloudClient.Dispose ();
						throw;
						}
					catch (Exception exc) when (exc is PowerwallException)
						{
						LibraryLog.FailedToConnectUsingCloudMode (_log, exc.Message);
						cloudClient.TokensRefreshed -= OnCloudTokensRefreshed;
						cloudClient.Dispose ();
						return false;
						}

					_lifetime.Commit (() => Volatile.Write (ref _client, cloudClient));
					return true;

				case PowerwallMode.FleetApi:
					var fleetApiClient = new PowerwallFleetApiClient (
						_options.Email,
						_options.FleetApiClientId ?? string.Empty,
						_options.CacheExpireSeconds,
						_options.Timeout,
						_options.FleetApiAccessToken,
						_options.FleetApiRefreshToken,
						_options.SiteId,
						_options.FleetApiRegion,
						_options.FleetApiAuthPath,
						_options.NoFleetApiTokenPersistence, _log);
					created = fleetApiClient;

					// Subscribed before authenticating for the same reason as the cloud case above: a
					// refresh-token rotation can occur during the initial bootstrap refresh.
					fleetApiClient.TokensRefreshed += OnFleetApiTokensRefreshed;
					try
						{
						await fleetApiClient.AuthenticateAsync (cancellationToken).ConfigureAwait (false);
						}
					catch (PowerwallFleetApiNoTeslaAuthFileException)
						{
						// Missing or unusable tokens are a configuration problem the caller must fix, so
						// surface it rather than reporting a transient connection failure.
						fleetApiClient.TokensRefreshed -= OnFleetApiTokensRefreshed;
						fleetApiClient.Dispose ();
						throw;
						}
					catch (Exception exc) when (exc is PowerwallException)
						{
						LibraryLog.FailedToConnectUsingFleetAPIMode (_log, exc.Message);
						fleetApiClient.TokensRefreshed -= OnFleetApiTokensRefreshed;
						fleetApiClient.Dispose ();
						return false;
						}

					_lifetime.Commit (() => Volatile.Write (ref _client, fleetApiClient));
					return true;

				default:
					LibraryLog.UnableToDetermineModeToConnect (_log);
					throw new PowerwallInvalidConfigurationException ("Unable to determine mode to connect.");
				}
			}
		finally
			{
			if (created is not null && !ReferenceEquals (created, Volatile.Read (ref _client)))
				DisposeClient (created);
			}
		}

	/// <summary>
	/// Determines whether the gateway is reachable by attempting to read its status.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns><see langword="true"/> when the gateway responds with status; otherwise <see langword="false"/>.</returns>
	public async Task<bool> IsConnectedAsync (CancellationToken cancellationToken = default)
		{
		try
			{
			if (Mode == PowerwallMode.Local)
				{
				var payload = await RequireClient ().PollAsync ("/api/system_status/soe", force: true, cancellationToken: cancellationToken).ConfigureAwait (false);
				return JsonHelper.DeserializeOrNull<StateOfEnergy> (payload) is not null;
				}
			return await StatusAsync (cancellationToken).ConfigureAwait (false) is not null;
			}
		catch (PowerwallException)
			{
			return false;
			}
		}

	/// <summary>
	/// Queries the gateway for the raw response body of an arbitrary API endpoint.
	/// </summary>
	/// <param name="api">The API endpoint to query.</param>
	/// <param name="force">When <see langword="true"/>, bypasses the cache.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw response body, or <see langword="null"/> when no payload is available.</returns>
	public Task<string?> PollAsync (string api, bool force = false, CancellationToken cancellationToken = default) =>
		RequireClient ().PollAsync (api, force, cancellationToken: cancellationToken);

	/// <summary>
	/// Sends a command to an arbitrary API endpoint.
	/// </summary>
	/// <param name="api">The API endpoint to post to.</param>
	/// <param name="payload">The payload to send; serialized as JSON.</param>
	/// <param name="din">System DIN, when required by the endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw response body, or <see langword="null"/> when no payload is available.</returns>
	public Task<string?> PostAsync (string api, object? payload, string? din = null, CancellationToken cancellationToken = default) =>
		RequireClient ().PostAsync (api, payload, din, cancellationToken: cancellationToken);

	/// <summary>
	/// Returns the battery charge level percentage.
	/// </summary>
	/// <param name="scale">When <see langword="true"/>, converts the raw level to the Tesla app scale, flooring readings at or below the 5% reserve to zero.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The battery level percentage, or <see langword="null"/> when unavailable.</returns>
	public async Task<double?> LevelAsync (bool scale = false, CancellationToken cancellationToken = default)
		{
		var payload = await RequireClient ().PollAsync ("/api/system_status/soe", cancellationToken: cancellationToken).ConfigureAwait (false);
		StateOfEnergy? soe = JsonHelper.DeserializeOrNull<StateOfEnergy> (payload);
		if (soe is null)
			return null;

		var level = soe.Percentage;
		return ScaleBatteryLevel (level, scale);
		}

	/// <summary>
	/// Returns a validated battery percentage, optionally bypassing the measurement cache.
	/// </summary>
	/// <param name="scale">Converts the raw percentage to the Tesla app scale with a zero floor at the 5% reserve.</param>
	/// <param name="force">Bypasses cached measurements without bypassing transport authentication or device backoff.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The battery percentage, or <see langword="null"/> if the response has no finite numeric percentage.</returns>
	/// <remarks>
	/// Performs one battery observation. A forced observation can establish freshness for availability checks;
	/// a cached result cannot. Unavailable responses remain null; transport exceptions and cancellation propagate to the caller.
	/// Unlike the legacy <see cref="LevelAsync"/> contract, absent, malformed and nonnumeric measurements remain unavailable.
	/// </remarks>
	public async Task<double?> GetBatteryLevelAsync (bool scale = false, bool force = false, CancellationToken cancellationToken = default)
		{
		cancellationToken.ThrowIfCancellationRequested ();
		var payload = await RequireClient ().PollAsync ("/api/system_status/soe", force: force, cancellationToken: cancellationToken).ConfigureAwait (false);
		cancellationToken.ThrowIfCancellationRequested ();
		BatteryLevelResponse? response = JsonHelper.DeserializeOrNull<BatteryLevelResponse> (payload);
		if (response?.Percentage is not double level || double.IsNaN (level) || double.IsInfinity (level))
			return null;
		return ScaleBatteryLevel (level, scale);
		}

	private static double ScaleBatteryLevel (double level, bool scale) =>
		scale ? Math.Max (0d, (level / 0.95) - (5 / 0.95)) : level;

	/// <summary>
	/// Returns the instantaneous power flows for site, solar, battery, and load.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>A <see cref="PowerSnapshot"/> in watts, with zero defaults for unavailable flows for compatibility.</returns>
	/// <remarks>Use <see cref="GetPowerReadingsAsync"/> to distinguish missing readings from reported zeroes.</remarks>
	public Task<PowerSnapshot> PowerAsync (CancellationToken cancellationToken = default) =>
		RequireClient ().PowerAsync (cancellationToken);

	/// <summary>Returns instantaneous power flows while preserving unavailable readings as null.</summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>Site, solar, battery and home power in watts; reported zeroes remain zero.</returns>
	public Task<PowerReadings> GetPowerReadingsAsync (CancellationToken cancellationToken = default) =>
		RequireClient ().GetPowerReadingsAsync (cancellationToken);

	/// <summary>Returns the grid (site) power in watts.</summary>
	/// <param name="verbose">When <see langword="true"/>, reads directly from the meter aggregates endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The site power in watts, or <see langword="null"/> when unavailable.</returns>
	public Task<double?> SiteAsync (bool verbose = false, CancellationToken cancellationToken = default) =>
		RequireClient ().FetchPowerAsync ("site", verbose, cancellationToken);

	/// <summary>Returns the solar generation power in watts.</summary>
	/// <param name="verbose">When <see langword="true"/>, reads directly from the meter aggregates endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The solar power in watts, or <see langword="null"/> when unavailable.</returns>
	public Task<double?> SolarAsync (bool verbose = false, CancellationToken cancellationToken = default) =>
		RequireClient ().FetchPowerAsync ("solar", verbose, cancellationToken);

	/// <summary>Returns the battery power flow in watts.</summary>
	/// <param name="verbose">When <see langword="true"/>, reads directly from the meter aggregates endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The battery power in watts, or <see langword="null"/> when unavailable.</returns>
	public Task<double?> BatteryAsync (bool verbose = false, CancellationToken cancellationToken = default) =>
		RequireClient ().FetchPowerAsync ("battery", verbose, cancellationToken);

	/// <summary>Returns the home (load) power usage in watts.</summary>
	/// <param name="verbose">When <see langword="true"/>, reads directly from the meter aggregates endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The load power in watts, or <see langword="null"/> when unavailable.</returns>
	public Task<double?> LoadAsync (bool verbose = false, CancellationToken cancellationToken = default) =>
		RequireClient ().FetchPowerAsync ("load", verbose, cancellationToken);

	/// <summary>Alias for <see cref="SiteAsync"/>; returns the grid power usage in watts.</summary>
	/// <param name="verbose">When <see langword="true"/>, reads directly from the meter aggregates endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The grid power in watts, or <see langword="null"/> when unavailable.</returns>
	public Task<double?> GridAsync (bool verbose = false, CancellationToken cancellationToken = default) =>
		SiteAsync (verbose, cancellationToken);

	/// <summary>Alias for <see cref="LoadAsync"/>; returns the home power usage in watts.</summary>
	/// <param name="verbose">When <see langword="true"/>, reads directly from the meter aggregates endpoint.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The home power in watts, or <see langword="null"/> when unavailable.</returns>
	public Task<double?> HomeAsync (bool verbose = false, CancellationToken cancellationToken = default) =>
		LoadAsync (verbose, cancellationToken);

	/// <summary>
	/// Returns the configured site name from <c>/api/site_info/site_name</c>.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The site name, or <see langword="null"/> when unavailable.</returns>
	public async Task<string?> SiteNameAsync (CancellationToken cancellationToken = default)
		{
		var payload = await RequireClient ().PollAsync ("/api/site_info/site_name", cancellationToken: cancellationToken).ConfigureAwait (false);
		return JsonHelper.DeserializeOrNull<SiteName> (payload)?.Name;
		}

	/// <summary>
	/// Returns the deserialized gateway status from <c>/api/status</c>.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The <see cref="GatewayStatus"/>, or <see langword="null"/> when unavailable.</returns>
	public async Task<GatewayStatus?> StatusAsync (CancellationToken cancellationToken = default)
		{
		var payload = await RequireClient ().PollAsync ("/api/status", cancellationToken: cancellationToken).ConfigureAwait (false);
		return JsonHelper.DeserializeOrNull<GatewayStatus> (payload);
		}

	/// <summary>Returns the gateway firmware version string.</summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The version string, or <see langword="null"/> when unavailable.</returns>
	public async Task<string?> VersionAsync (CancellationToken cancellationToken = default) =>
		(await StatusAsync (cancellationToken).ConfigureAwait (false))?.Version;

	/// <summary>Returns the gateway firmware version as a comparable integer.</summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The comparable integer version, or <see langword="null"/> when unavailable.</returns>
	public async Task<long?> VersionIntAsync (CancellationToken cancellationToken = default) =>
		VersionHelper.ParseVersion (await VersionAsync (cancellationToken).ConfigureAwait (false));

	/// <summary>Returns the system uptime string.</summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The uptime string, or <see langword="null"/> when unavailable.</returns>
	public async Task<string?> UptimeAsync (CancellationToken cancellationToken = default) =>
		(await StatusAsync (cancellationToken).ConfigureAwait (false))?.UpTimeSeconds;

	/// <summary>Returns the system device identification number (DIN).</summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The DIN, or <see langword="null"/> when unavailable.</returns>
	public async Task<string?> DinAsync (CancellationToken cancellationToken = default) =>
		(await StatusAsync (cancellationToken).ConfigureAwait (false))?.Din;

	/// <summary>
	/// Returns the full system status from <c>/api/system_status</c>.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The <see cref="SystemStatus"/>, or <see langword="null"/> when unavailable.</returns>
	public async Task<SystemStatus?> SystemStatusAsync (CancellationToken cancellationToken = default)
		{
		var payload = await RequireClient ().PollAsync ("/api/system_status", cancellationToken: cancellationToken).ConfigureAwait (false);
		return JsonHelper.DeserializeOrNull<SystemStatus> (payload);
		}

	/// <summary>
	/// Returns detailed per-battery information keyed by package serial number.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>A map of serial number to <see cref="BatteryBlock"/>, or <see langword="null"/> when unavailable.</returns>
	public async Task<IReadOnlyDictionary<string, BatteryBlock>?> BatteryBlocksAsync (CancellationToken cancellationToken = default)
		{
		SystemStatus? status = await SystemStatusAsync (cancellationToken).ConfigureAwait (false);
		if (status?.BatteryBlocks is null)
			return null;

		var result = new Dictionary<string, BatteryBlock> ();
		foreach (BatteryBlock block in status.BatteryBlocks)
			{
			if (!string.IsNullOrWhiteSpace (block.PackageSerialNumber))
				result[block.PackageSerialNumber!] = block;
			}

		return result;
		}

	/// <summary>
	/// Returns the grid status as a normalized value (Up, Down, or Syncing).
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The <see cref="GridStatus"/>, or <see langword="null"/> when it cannot be determined.</returns>
	public async Task<GridStatus?> GridStatusAsync (CancellationToken cancellationToken = default)
		{
		var payload = await RequireClient ().PollAsync ("/api/system_status/grid_status", cancellationToken: cancellationToken).ConfigureAwait (false);
		GridStatusResponse? response = JsonHelper.DeserializeOrNull<GridStatusResponse> (payload);
		return response?.GridStatus switch
			{
				"SystemGridConnected" => GridStatus.Up,
				"SystemIslandedActive" => GridStatus.Down,
				"SystemMicroGridFaulted" => GridStatus.Down,
				"SystemWaitForUser" => GridStatus.Down,
				"SystemTransitionToGrid" => GridStatus.Syncing,
				"SystemTransitionToIsland" => GridStatus.Syncing,
				"SystemIslandedReady" => GridStatus.Syncing,
				_ => null
				};
		}

	/// <summary>
	/// Returns the battery backup reserve percentage.
	/// </summary>
	/// <param name="scale">When <see langword="true"/> (default), applies the Tesla app 5% reserve calculation.</param>
	/// <param name="force">When <see langword="true"/>, bypasses the cache.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The reserve percentage, or <see langword="null"/> when unavailable.</returns>
	public async Task<double?> GetReserveAsync (bool scale = true, bool force = false, CancellationToken cancellationToken = default)
		{
		OperationResponse? operation = await GetOperationAsync (force, cancellationToken).ConfigureAwait (false);
		return operation?.BackupReservePercent is not double percent ? null : scale ? Math.Max (0, (percent / 0.95) - (5 / 0.95)) : percent;
		}

	/// <summary>
	/// Returns the active battery operation mode.
	/// </summary>
	/// <param name="force">When <see langword="true"/>, bypasses the cache.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The operation mode, or <see langword="null"/> when unavailable.</returns>
	public async Task<string?> GetModeAsync (bool force = false, CancellationToken cancellationToken = default) =>
		(await GetOperationAsync (force, cancellationToken).ConfigureAwait (false))?.RealMode;

	/// <summary>
	/// Sets the battery backup reserve level.
	/// </summary>
	/// <param name="level">Reserve level in percent (0 - 100).</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw operation result body, or <see langword="null"/> when the call fails.</returns>
	/// <exception cref="InvalidBatteryReserveLevelException">Thrown when <paramref name="level"/> is outside 0 - 100.</exception>
	public Task<string?> SetReserveAsync (double level, CancellationToken cancellationToken = default) =>
		SetOperationAsync (level, null, cancellationToken);

	/// <summary>
	/// Sets the battery operation mode.
	/// </summary>
	/// <param name="mode">Operation mode (for example <c>self_consumption</c>, <c>backup</c>, or <c>autonomous</c>).</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw operation result body, or <see langword="null"/> when the call fails.</returns>
	public Task<string?> SetModeAsync (string mode, CancellationToken cancellationToken = default) =>
		SetOperationAsync (null, mode, cancellationToken);

	/// <summary>
	/// Sets the battery operation mode and/or reserve level.
	/// </summary>
	/// <param name="level">Reserve level in percent (0 - 100); when <see langword="null"/>, the current level is retained.</param>
	/// <param name="mode">Operation mode; when <see langword="null"/>, the current mode is retained.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw operation result body, or <see langword="null"/> when the call fails.</returns>
	/// <exception cref="InvalidBatteryReserveLevelException">Thrown when <paramref name="level"/> is outside 0 - 100.</exception>
	public async Task<string?> SetOperationAsync (double? level = null, string? mode = null, CancellationToken cancellationToken = default)
		{
		if (level is double value && (double.IsNaN (value) || double.IsInfinity (value) || value < 0 || value > 100))
			throw new InvalidBatteryReserveLevelException ("Level can be in range of 0 to 100 only.");

		RequireClient ();
		if (level is null && mode is null)
			return null;
		if (mode is not null && string.IsNullOrWhiteSpace (mode))
			throw new ArgumentException ("Operation mode must not be empty.", nameof (mode));

		if (RequireClient () is PowerwallTedapiClient)
			return await WriteLocalSettingsResultAsync (new LocalSettingsUpdate { BackupReservePercent = level, OperationMode = mode }, cancellationToken).ConfigureAwait (false);

		// Classic local gateways replace the complete operation object. Cloud/Fleet issue separate commands.
		if (Mode == PowerwallMode.Local)
			{
			level ??= await GetReserveAsync (scale: false, cancellationToken: cancellationToken).ConfigureAwait (false);
			mode ??= await GetModeAsync (cancellationToken: cancellationToken).ConfigureAwait (false);
			if (level is null || mode is null)
				return null;
			}
		var payload = new OperationRequest { BackupReservePercent = level, RealMode = mode };

		var din = await DinAsync (cancellationToken).ConfigureAwait (false);
		return await RequireClient ().PostAsync ("/api/operation", payload, din, cancellationToken: cancellationToken).ConfigureAwait (false);
		}

	/// <summary>
	/// Returns the estimated backup time remaining on the battery, in hours.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The time remaining in hours, or <see langword="null"/> when it cannot be determined.</returns>
	public Task<double?> GetTimeRemainingAsync (CancellationToken cancellationToken = default) =>
		RequireClient ().GetTimeRemainingAsync (cancellationToken);


	/// <summary>Changes selected settings over the connected signed local transport.</summary>
	/// <remarks>Requires AllowLocalControl. Uses a fresh configuration hash to avoid overwriting concurrent changes.</remarks>
	/// <param name="update">Settings to change; null fields preserve current values. Reserve uses the Tesla app scale.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The gateway acknowledgement, which does not establish physical actuation.</returns>
	public Task<LocalCommandResult> UpdateLocalSettingsAsync (LocalSettingsUpdate update, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().UpdateSettingsAsync (update, cancellationToken);


	/// <summary>Reads manual and scheduled backup events through signed local access.</summary>
	/// <remarks>Uses only the signed local connection. A command acknowledgement does not prove physical actuation.</remarks>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The typed gateway response.</returns>
	public Task<LocalBackupEvents> GetLocalBackupEventsAsync (CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetBackupEventsAsync (cancellationToken);


	/// <summary>Replaces the manual backup event with maximum backup starting now. Requires AllowLocalControl.</summary>
	/// <remarks>Uses only the signed local connection. A command acknowledgement does not prove physical actuation.</remarks>
	/// <param name="duration">Whole-second duration of at least one minute. Any previous manual event is cancelled before scheduling.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The typed gateway response.</returns>
	public Task<LocalCommandResult> ScheduleLocalMaxBackupAsync (TimeSpan duration, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().ScheduleMaxBackupAsync (duration, cancellationToken);


	/// <summary>Cancels the manual maximum-backup event. Requires AllowLocalControl.</summary>
	/// <remarks>Uses only the signed local connection. A command acknowledgement does not prove physical actuation.</remarks>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The typed gateway response.</returns>
	public Task<LocalCommandResult> CancelLocalMaxBackupAsync (CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().CancelMaxBackupAsync (cancellationToken);


	/// <summary>Requests intentional islanding by opening the grid contactor. Requires AllowLocalControl.</summary>
	/// <remarks>Uses only the signed local connection. A command acknowledgement does not prove physical actuation.</remarks>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The typed gateway response.</returns>
	public Task<LocalGridCommandResult> GoOffGridAsync (CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GoOffGridAsync (cancellationToken);


	/// <summary>Requests grid reconnection by closing the grid contactor. Requires AllowLocalControl.</summary>
	/// <remarks>Uses only the signed local connection. A command acknowledgement does not prove physical actuation.</remarks>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The typed gateway response.</returns>
	public Task<LocalGridCommandResult> ReconnectGridAsync (CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().ReconnectGridAsync (cancellationToken);

	/// <summary>Reads IEEE 2030.5 service metadata without starting or changing a procedure.</summary>
	/// <remarks>Uses the captured June 2026 supplemental vendor query independently of the regular telemetry query version.
	/// Firmware must accept that query. No cloud fallback, mutation or automatic procedure is performed.</remarks>
	/// <param name="force">Bypasses cached results but never device backoff.</param>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>Reported metadata, or null when the device returns no section.</returns>
	public Task<LocalIeee20305Telemetry?> GetLocalIeee20305Async (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetIeee20305Async (force, cancellationToken);

	/// <summary>Reads stored inverter self-test status and results without starting or changing a procedure.</summary>
	/// <remarks>Uses the captured June 2026 supplemental vendor query independently of the regular telemetry query version.
	/// Firmware must accept that query. No cloud fallback, mutation or automatic procedure is performed.</remarks>
	/// <param name="force">Bypasses cached results but never device backoff.</param>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>Reported metadata, or null when the device returns no section.</returns>
	public Task<LocalInverterSelfTests?> GetLocalInverterSelfTestsAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetInverterSelfTestsAsync (force, cancellationToken);

	/// <summary>Reads stored protection-test status and results without starting or changing a procedure.</summary>
	/// <remarks>Uses the captured June 2026 supplemental vendor query independently of the regular telemetry query version.
	/// Firmware must accept that query. No cloud fallback, mutation or automatic procedure is performed.</remarks>
	/// <param name="force">Bypasses cached results but never device backoff.</param>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>Reported metadata, or null when the device returns no section.</returns>
	public Task<LocalProtectionTestStatus?> GetLocalProtectionTestStatusAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetProtectionTestStatusAsync (force, cancellationToken);

	/// <summary>Reads network diagnostics from the connected local TEDAPI gateway.</summary>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>Reported Wi-Fi, Ethernet and cellular status.</returns>
	public Task<LocalNetworkStatus> GetLocalNetworkStatusAsync (CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetNetworkStatusAsync (cancellationToken);

	/// <summary>Reads the authorized clients of the connected local TEDAPI gateway.</summary>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>The gateway's current list of paired keys.</returns>
	public Task<LocalAuthorizedClients> GetLocalAuthorizedClientsAsync (CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetAuthorizedClientsAsync (cancellationToken);

	/// <summary>Revokes one authorized client over signed local TEDAPI with AllowLocalControl enabled.</summary>
	/// <param name="fingerprint">The full SHA-256 fingerprint listed by the gateway.</param>
	/// <param name="allowCurrentKey">Opt in to removing the active signing key and closing the local session.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>True when the gateway confirms removal, or false if no unique matching key exists.</returns>
	public Task<bool> RemoveLocalAuthorizedClientAsync (string fingerprint, bool allowCurrentKey = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().RemoveAuthorizedClientAsync (fingerprint, allowCurrentKey, cancellationToken);

	private PowerwallTedapiClient RequireTedapiClient () =>
		RequireClient () as PowerwallTedapiClient
			?? throw new PowerwallNotSupportedException ("This operation requires a TEDAPI local connection.");

	private async Task<string?> WriteLocalSettingsResultAsync (LocalSettingsUpdate update, CancellationToken cancellationToken) =>
		JsonHelper.Serialize (await RequireTedapiClient ().UpdateSettingsAsync (update, cancellationToken).ConfigureAwait (false));

	private async Task<bool?> ReadLocalGridChargingAsync (bool force, CancellationToken cancellationToken) =>
		(await RequireTedapiClient ().GetConfigurationAsync (force, cancellationToken).ConfigureAwait (false)).Site?.GridChargingDisallowed is bool blocked ? !blocked : null;

	private async Task<string?> ReadLocalGridExportAsync (bool force, CancellationToken cancellationToken) =>
		(await RequireTedapiClient ().GetConfigurationAsync (force, cancellationToken).ConfigureAwait (false)).Site?.GridExport;

	/// <summary>Enrolls an RSA public key for subsequent independent local access to the selected energy site.</summary>
	/// <remarks>
	/// Uses the existing authenticated Owner or Fleet connection and sends only the public key.
	/// This changes the site's authorized-client list and may require physical verification.
	/// The library never initiates physical verification or switches household power.
	/// Keep the caller-owned private key securely for use with a separate local connection.
	/// After an uncertain outcome, call <see cref="GetLocalKeyStatusAsync"/> before attempting enrollment again.
	/// </remarks>
	/// <param name="signingKey">Caller-owned 4096-bit RSA key; it is not disposed or persisted by this operation.</param>
	/// <param name="description">Nonempty user-visible label for the authorized local client.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The reported authorization state and public-key fingerprint. Pending verification is not authorization.</returns>
	/// <exception cref="ArgumentException">The key size or description is invalid.</exception>
	/// <exception cref="PowerwallNotSupportedException">The connection is not an authenticated Owner or Fleet connection.</exception>
	public Task<LocalKeyRegistration> RegisterLocalKeyAsync (RSA signingKey, string description, CancellationToken cancellationToken = default)
		{
		if (string.IsNullOrWhiteSpace (description))
			throw new ArgumentException ("A local client description is required.", nameof (description));
		return RequestLocalKeyAsync (signingKey, description, cancellationToken);
		}

	/// <summary>Reads the selected energy site's authorization state for one specific RSA public key.</summary>
	/// <remarks>
	/// Uses the existing authenticated Owner or Fleet connection. It does not enroll keys or modify power settings.
	/// A verified state belonging to another client never establishes authorization for this key.
	/// Local connections do not invoke this cloud operation automatically.
	/// </remarks>
	/// <param name="signingKey">Caller-owned 4096-bit RSA key whose public authorization should be checked.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The key's authorization state, or Unknown if the response does not establish a recognized state for that key.</returns>
	/// <exception cref="ArgumentException">The key size is invalid.</exception>
	/// <exception cref="PowerwallNotSupportedException">The connection is not an authenticated Owner or Fleet connection.</exception>
	public Task<LocalKeyRegistration> GetLocalKeyStatusAsync (RSA signingKey, CancellationToken cancellationToken = default) =>
		RequestLocalKeyAsync (signingKey, null, cancellationToken);

	private Task<LocalKeyRegistration> RequestLocalKeyAsync (RSA signingKey, string? description, CancellationToken cancellationToken)
		{
		cancellationToken.ThrowIfCancellationRequested ();
#if NETFRAMEWORK
		if (signingKey is null)
			throw new ArgumentNullException (nameof (signingKey));
#else
		ArgumentNullException.ThrowIfNull (signingKey);
#endif
		if (signingKey.KeySize != 4096)
			throw new ArgumentException ("Local signing requires a 4096-bit RSA key.", nameof (signingKey));
		var client = RequireClient () as ILocalKeyEnrollmentClient
			?? throw new PowerwallNotSupportedException ("Key enrollment requires an authenticated Owner or Fleet connection.");
		return client.LocalKeyAsync (TedapiSigning.PublicKeyDer (signingKey), description, cancellationToken);
		}

	/// <summary>Reads local gateway identity, installed firmware and update details without starting an update.</summary>
	/// <param name="force">Bypasses cached information, but never device backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Typed local system information.</returns>
	public Task<LocalSystemInformation> GetLocalSystemInformationAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetSystemInformationAsync (force, cancellationToken);

	/// <summary>Reads the local gateway's reported sync-board uptime and clock.</summary>
	/// <param name="force">Bypasses cached telemetry but never gateway backoff.</param>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>Gateway uptime, or null when the hardware or selected TEDAPI query cannot provide it.</returns>
	public Task<LocalGatewayUptime?> GetLocalGatewayUptimeAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetGatewayUptimeAsync (force, cancellationToken);

	/// <summary>Reads configured local Powerwall devices, legacy bus telemetry and identified battery summaries.</summary>
	/// <param name="force">Bypasses telemetry caches but never device backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Sequential device readings, with explicit unavailable results for unsupported follower routes.</returns>
	public Task<LocalDeviceSnapshot> GetLocalDeviceSnapshotAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetDeviceSnapshotAsync (force, cancellationToken);

	/// <summary>Explicitly reads local customer meter readings and reported lifetime energy counters, without cloud access.</summary>
	/// <param name="force">Bypasses cached readings, but never device backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Reported native meter measurements; unsupported firmware returns an exception.</returns>
	public Task<MeterAggregates> GetLocalNativeMeterAggregatesAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetNativeMeterAggregatesAsync (force, cancellationToken);

	/// <summary>Reads detailed configured local meter aggregates, retaining missing values and converting cumulative energy to watt-hours.</summary>
	/// <param name="force">Bypasses cached configuration and telemetry but not device backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Typed site, solar, battery and load meter summaries.</returns>
	public Task<MeterAggregates> GetLocalMeterAggregatesAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetDetailedMeterAggregatesAsync (force, cancellationToken);

	/// <summary>Reads local meter channels with their configured locations and real-power scaling.</summary>
	/// <param name="force">Bypasses cached configuration and telemetry but not device backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Separate typed channels for each reported Neurio or Tesla remote meter.</returns>
	public Task<IReadOnlyList<LocalConfiguredMeter>> GetLocalMeterReadingsAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetMeterReadingsAsync (force, cancellationToken);

	/// <summary>Reads non-secret local configuration through the connected TEDAPI transport.</summary>
	/// <param name="force">Bypasses the configuration cache but not gateway backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>The gateway's non-secret configuration fields.</returns>
	public Task<LocalConfiguration> GetLocalConfigurationAsync (bool force = false, CancellationToken cancellationToken = default) =>
		(RequireClient () as PowerwallTedapiClient
			?? throw new PowerwallNotSupportedException ("This operation requires a TEDAPI local connection."))
			.GetConfigurationAsync (force, cancellationToken);
	/// <summary>Reads typed local TEDAPI controller telemetry without contacting a cloud service.</summary>
	/// <param name="force">Bypasses the measurement cache but not gateway backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Gateway controller measurements.</returns>
	public Task<LocalTelemetry> GetLocalTelemetryAsync (bool force = false, CancellationToken cancellationToken = default) =>
		(RequireClient () as PowerwallTedapiClient
			?? throw new PowerwallNotSupportedException ("This operation requires a TEDAPI local connection."))
			.GetTelemetryAsync (force, cancellationToken);


	/// <summary>Reads detailed local controller telemetry, including remote-meter measurements.</summary>
	/// <param name="force">Bypasses cached measurements but not gateway backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Typed reported telemetry without cloud access.</returns>
	public Task<LocalTelemetry> GetLocalDetailedTelemetryAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetDetailedTelemetryAsync (force, cancellationToken);
	/// <summary>Reads typed Powerwall 3 component measurements without contacting a cloud service.</summary>
	/// <param name="force">Bypasses the measurement cache but not gateway backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Component measurements and alerts.</returns>
	public Task<LocalComponentTelemetry> GetLocalComponentsAsync (bool force = false, CancellationToken cancellationToken = default) =>
		(RequireClient () as PowerwallTedapiClient
			?? throw new PowerwallNotSupportedException ("This operation requires a TEDAPI local connection."))
			.GetComponentsAsync (force, cancellationToken);
	/// <summary>Reads one identified Powerwall's components over the configured local transport.</summary>
	/// <remarks>Follower routing requires setup Wi-Fi. Signed LAN is limited to the connected unit.</remarks>
	/// <param name="deviceDin">Device identifier from local configuration.</param>
	/// <param name="force">Bypasses cached measurements but not device backoff.</param>
	/// <param name="cancellationToken">Cancels the operation.</param>
	/// <returns>Typed measurements from the requested device.</returns>
	public Task<LocalComponentTelemetry> GetLocalComponentsAsync (string deviceDin, bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetComponentsAsync (deviceDin, force, cancellationToken);

	/// <summary>
	/// Returns the list of Tesla energy sites available to the authenticated account (cloud or FleetAPI mode only).
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The available sites, or an empty list when none are found.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<IReadOnlyList<CloudSite>> GetSitesAsync (CancellationToken cancellationToken = default) =>
		RequireEnergySiteClient ().GetSitesAsync (cancellationToken);

	/// <summary>
	/// Switches the active Tesla energy site without reconnecting (cloud or FleetAPI mode only).
	/// </summary>
	/// <param name="siteId">The Tesla energy site identifier to switch to.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns><see langword="true"/> when the site was found and selected; otherwise <see langword="false"/>.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<bool> ChangeSiteAsync (string siteId, CancellationToken cancellationToken = default) =>
		RequireEnergySiteClient ().ChangeSiteAsync (siteId, cancellationToken);

	/// <summary>
	/// Enables or disables charging the battery from the grid (cloud, Fleet, or signed local access).
	/// </summary>
	/// <param name="enabled"><see langword="true"/> to allow grid charging; <see langword="false"/> to disallow it.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw response body, or <see langword="null"/> when the call fails.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<string?> SetGridChargingAsync (bool enabled, CancellationToken cancellationToken = default) =>
		RequireClient () is PowerwallTedapiClient
			? WriteLocalSettingsResultAsync (new LocalSettingsUpdate { GridChargingEnabled = enabled }, cancellationToken)
			: RequireEnergySiteClient ().SetGridChargingAsync (enabled, cancellationToken);

	/// <summary>
	/// Returns whether charging the battery from the grid is currently allowed (cloud, Fleet, or TEDAPI access).
	/// </summary>
	/// <param name="force">When <see langword="true"/>, bypasses the cache.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns><see langword="true"/> when grid charging is allowed, <see langword="false"/> when disallowed, or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<bool?> GetGridChargingAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireClient () is PowerwallTedapiClient ? ReadLocalGridChargingAsync (force, cancellationToken)
			: RequireEnergySiteClient ().GetGridChargingAsync (force, cancellationToken);

	/// <summary>
	/// Sets the grid export rule (cloud, Fleet, or signed local access).
	/// </summary>
	/// <param name="mode">The export rule: <c>battery_ok</c>, <c>pv_only</c>, or <c>never</c>.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw response body, or <see langword="null"/> when the call fails.</returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="mode"/> is not a valid export rule.</exception>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<string?> SetGridExportAsync (string mode, CancellationToken cancellationToken = default) =>
		mode is not ("battery_ok" or "pv_only" or "never")
			? throw new ArgumentException ($"Invalid grid export mode '{mode}'. Must be 'battery_ok', 'pv_only', or 'never'.", nameof (mode))
			: RequireClient () is PowerwallTedapiClient
				? WriteLocalSettingsResultAsync (new LocalSettingsUpdate { GridExport = mode }, cancellationToken)
				: RequireEnergySiteClient ().SetGridExportAsync (mode, cancellationToken);

	/// <summary>
	/// Returns the current grid export rule (cloud, Fleet, or TEDAPI access).
	/// </summary>
	/// <param name="force">When <see langword="true"/>, bypasses the cache.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The export rule (<c>battery_ok</c>, <c>pv_only</c>, or <c>never</c>), or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<string?> GetGridExportAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireClient () is PowerwallTedapiClient ? ReadLocalGridExportAsync (force, cancellationToken)
			: RequireEnergySiteClient ().GetGridExportAsync (force, cancellationToken);

	/// <summary>
	/// Enables or disables Storm Watch (predictive pre-charging ahead of severe weather) (cloud mode only).
	/// This is the same setting available from the Tesla™ app.
	/// </summary>
	/// <param name="enabled"><see langword="true"/> to enable Storm Watch; <see langword="false"/> to disable it.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw response body, or <see langword="null"/> when the call fails.</returns>
	/// <exception cref="PowerwallCloudNotImplementedException">Thrown when the active connection is not in cloud mode.</exception>
	public Task<string?> SetStormWatchAsync (bool enabled, CancellationToken cancellationToken = default) =>
		RequireCloudClient ().SetStormWatchAsync (enabled, cancellationToken);

	/// <summary>
	/// Returns whether Storm Watch is currently enabled (cloud mode only).
	/// </summary>
	/// <param name="force">When <see langword="true"/>, bypasses the cache.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns><see langword="true"/> when Storm Watch is enabled, <see langword="false"/> when disabled, or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="PowerwallCloudNotImplementedException">Thrown when the active connection is not in cloud mode.</exception>
	public Task<bool?> GetStormWatchAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireCloudClient ().GetStormWatchAsync (force, cancellationToken);

	/// <summary>
	/// Returns raw energy history for the active site (cloud or FleetAPI mode only).
	/// </summary>
	/// <remarks>
	/// Tesla has permanently removed the underlying <c>/history</c> endpoint (it now responds with HTTP 410 Gone).
	/// This method faithfully mirrors the upstream pypowerwall <c>get_history()</c> shim but will therefore throw
	/// an endpoint-removed exception at call time. Use <see cref="GetCalendarHistoryAsync"/>
	/// (which targets the current <c>/calendar_history</c> endpoint and accepts a superset of kinds) instead.
	/// </remarks>
	/// <param name="kind">The history kind: <c>power</c>, <c>energy</c>, <c>backup</c>, or <c>self_consumption</c>.</param>
	/// <param name="period">The aggregation period: <c>day</c>, <c>week</c>, <c>month</c>, <c>year</c>, or <c>lifetime</c>. Defaults to <c>day</c> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw history JSON, or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="kind"/> or <paramref name="period"/> is not valid.</exception>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	/// <exception cref="PowerwallCloudEndpointRemovedException">Thrown because Tesla has removed the <c>/history</c> endpoint (cloud mode); use <see cref="GetCalendarHistoryAsync"/>.</exception>
	/// <exception cref="FleetApi.PowerwallFleetApiEndpointRemovedException">Thrown because Tesla has removed the <c>/history</c> endpoint (FleetAPI mode); use <see cref="GetCalendarHistoryAsync"/>.</exception>
	public Task<string?> GetHistoryAsync (
		string kind,
		string? period = null,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		period ??= DEFAULT_HISTORY_PERIOD;
		ValidateHistoryArguments (kind, period, _historyKinds);
		return RequireEnergySiteClient ().GetHistoryAsync (kind, period, timeZone, startDate, endDate, cancellationToken);
		}

	/// <summary>
	/// Returns raw calendar-aligned energy history for the active site (cloud or FleetAPI mode only).
	/// </summary>
	/// <param name="kind">The history kind: <c>power</c>, <c>soe</c>, <c>energy</c>, <c>backup</c>, <c>self_consumption</c>, <c>time_of_use_energy</c>, or <c>savings</c>.</param>
	/// <param name="period">The aggregation period: <c>day</c>, <c>week</c>, <c>month</c>, <c>year</c>, or <c>lifetime</c>. Defaults to <c>day</c> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw calendar history JSON, or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="kind"/> or <paramref name="period"/> is not valid.</exception>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public Task<string?> GetCalendarHistoryAsync (
		string kind,
		string? period = null,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		period ??= DEFAULT_HISTORY_PERIOD;
		ValidateHistoryArguments (kind, period, _calendarHistoryKinds);
		return RequireEnergySiteClient ().GetCalendarHistoryAsync (kind, period, timeZone, startDate, endDate, cancellationToken);
		}

	/// <summary>
	/// Returns strongly typed calendar-aligned energy history (the <c>energy</c> kind) for the active site
	/// (cloud or FleetAPI mode only). This is a typed convenience wrapper over <see cref="GetCalendarHistoryAsync"/>;
	/// use that method directly if raw JSON is preferred.
	/// </summary>
	/// <param name="period">The aggregation period. Defaults to <see cref="HistoryPeriod.Day"/> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The parsed energy-history points, in kilowatt-hours; empty when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public async Task<IReadOnlyList<EnergyHistoryPoint>> GetEnergyCalendarHistoryAsync (
		HistoryPeriod period = HistoryPeriod.Day,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		var json = await GetCalendarHistoryAsync ("energy", period.ToApiString (), timeZone, startDate, endDate, cancellationToken).ConfigureAwait (false);
		return CalendarHistoryParser.ParseEnergy (json);
		}

	/// <summary>
	/// Returns strongly typed calendar-aligned power history (the <c>power</c> kind) for the active site
	/// (cloud or FleetAPI mode only). This is a typed convenience wrapper over <see cref="GetCalendarHistoryAsync"/>;
	/// use that method directly if raw JSON is preferred.
	/// </summary>
	/// <param name="period">The aggregation period. Defaults to <see cref="HistoryPeriod.Day"/> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The parsed power-history points, in watts; empty when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public async Task<IReadOnlyList<PowerHistoryPoint>> GetPowerCalendarHistoryAsync (
		HistoryPeriod period = HistoryPeriod.Day,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		var json = await GetCalendarHistoryAsync ("power", period.ToApiString (), timeZone, startDate, endDate, cancellationToken).ConfigureAwait (false);
		return CalendarHistoryParser.ParsePower (json);
		}

	/// <summary>
	/// Returns strongly typed calendar-aligned state-of-energy history (the <c>soe</c> kind) for the active
	/// site (cloud or FleetAPI mode only). This is a typed convenience wrapper over <see cref="GetCalendarHistoryAsync"/>;
	/// use that method directly if raw JSON is preferred.
	/// </summary>
	/// <param name="period">The aggregation period. Defaults to <see cref="HistoryPeriod.Day"/> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The parsed state-of-energy points; empty when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public async Task<IReadOnlyList<StateOfEnergyHistoryPoint>> GetStateOfEnergyCalendarHistoryAsync (
		HistoryPeriod period = HistoryPeriod.Day,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		var json = await GetCalendarHistoryAsync ("soe", period.ToApiString (), timeZone, startDate, endDate, cancellationToken).ConfigureAwait (false);
		return CalendarHistoryParser.ParseStateOfEnergy (json);
		}

	/// <summary>
	/// Returns strongly typed calendar-aligned self-consumption history (the <c>self_consumption</c> kind)
	/// for the active site (cloud or FleetAPI mode only). This is a typed convenience wrapper over
	/// <see cref="GetCalendarHistoryAsync"/>; use that method directly if raw JSON is preferred.
	/// </summary>
	/// <param name="period">The aggregation period. Defaults to <see cref="HistoryPeriod.Day"/> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The parsed self-consumption points; empty when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public async Task<IReadOnlyList<SelfConsumptionHistoryPoint>> GetSelfConsumptionCalendarHistoryAsync (
		HistoryPeriod period = HistoryPeriod.Day,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		var json = await GetCalendarHistoryAsync ("self_consumption", period.ToApiString (), timeZone, startDate, endDate, cancellationToken).ConfigureAwait (false);
		return CalendarHistoryParser.ParseSelfConsumption (json);
		}

	/// <summary>
	/// Returns a strongly typed calendar-aligned backup (outage) event envelope (the <c>backup</c> kind) for
	/// the active site (cloud or FleetAPI mode only). This is a typed convenience wrapper over
	/// <see cref="GetCalendarHistoryAsync"/>; use that method directly if raw JSON is preferred. Individual
	/// event entries are exposed as loosely typed maps (mirroring <see cref="VitalsAsync"/>) because no
	/// backup event has yet been observed to confirm a per-event field schema.
	/// </summary>
	/// <param name="period">The aggregation period. Defaults to <see cref="HistoryPeriod.Day"/> when not specified.</param>
	/// <param name="timeZone">Optional IANA time zone name (for example <c>America/Los_Angeles</c>).</param>
	/// <param name="startDate">Optional inclusive RFC 3339 start timestamp.</param>
	/// <param name="endDate">Optional inclusive RFC 3339 end timestamp.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The parsed backup-history envelope; an empty envelope when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection does not support energy-site operations.</exception>
	public async Task<BackupHistory> GetBackupCalendarHistoryAsync (
		HistoryPeriod period = HistoryPeriod.Day,
		string? timeZone = null,
		string? startDate = null,
		string? endDate = null,
		CancellationToken cancellationToken = default)
		{
		var json = await GetCalendarHistoryAsync ("backup", period.ToApiString (), timeZone, startDate, endDate, cancellationToken).ConfigureAwait (false);
		return CalendarHistoryParser.ParseBackup (json);
		}

	/// <summary>
	/// Returns a summary of the authenticated Tesla account from <c>/api/1/users/me</c> (FleetAPI mode only).
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw account summary JSON, or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection is not in FleetAPI mode.</exception>
	public Task<string?> GetProfileAsync (CancellationToken cancellationToken = default) =>
		RequireFleetApiClient ().GetProfileAsync (cancellationToken);

	/// <summary>
	/// Returns the authenticated account's region and corresponding FleetAPI base URL from
	/// <c>/api/1/users/region</c> (FleetAPI mode only).
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The raw region info JSON, or <see langword="null"/> when unavailable.</returns>
	/// <exception cref="PowerwallNotSupportedException">Thrown when the active connection is not in FleetAPI mode.</exception>
	public Task<string?> GetRegionAsync (CancellationToken cancellationToken = default) =>
		RequireFleetApiClient ().GetRegionAsync (cancellationToken);

	/// <summary>
	/// Returns device vitals as a nested map of device name to that device's telemetry values.
	/// Vitals are available in cloud mode and on local firmware that still exposes the vitals payload.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The vitals map, or <see langword="null"/> when vitals are unavailable.</returns>
	public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>?> VitalsAsync (CancellationToken cancellationToken = default) =>
		RequireClient ().VitalsAsync (cancellationToken);

	/// <summary>
	/// Returns the distinct set of active alerts reported across all devices. Faithfully adapts the upstream
	/// pypowerwall <c>alerts()</c> method: alerts are collected from device vitals, and when vitals are
	/// unavailable (for example on newer local firmware) alerts fall back to the <c>/api/solar_powerwall</c> endpoint.
	/// </summary>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>The distinct alert names, ordered as first encountered; empty when none are active.</returns>
	public async Task<IReadOnlyList<string>> AlertsAsync (CancellationToken cancellationToken = default)
		{
		var alerts = new List<string> ();
		var seen = new HashSet<string> (StringComparer.Ordinal);

		IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? devices = await VitalsAsync (cancellationToken).ConfigureAwait (false);
		if (devices is { Count: > 0 })
			{
			foreach (IReadOnlyDictionary<string, object?> device in devices.Values)
				{
				if (!device.TryGetValue ("alerts", out var deviceAlerts) || deviceAlerts is null)
					continue;

				foreach (var alert in EnumerateAlertValues (deviceAlerts))
					{
					if (!string.IsNullOrEmpty (alert) && seen.Add (alert))
						alerts.Add (alert);
					}
				}

			return alerts;
			}

		// Vitals are not present on local firmware after 23.44; fall back to /api/solar_powerwall.
		var payload = await RequireClient ().PollAsync ("/api/solar_powerwall", cancellationToken: cancellationToken).ConfigureAwait (false);
		SolarPowerwallAlertsResponse? solar = JsonHelper.DeserializeOrNull<SolarPowerwallAlertsResponse> (payload);
		if (solar is null)
			return alerts;

		foreach (IReadOnlyDictionary<string, bool>? group in new[] { solar.PvacAlerts, solar.PvsAlerts })
			{
			if (group is null)
				continue;

			foreach (KeyValuePair<string, bool> flag in group)
				{
				if (flag.Value && seen.Add (flag.Key))
					alerts.Add (flag.Key);
				}
			}

		return alerts;
		}

	private static IEnumerable<string> EnumerateAlertValues (object deviceAlerts)
		{

		if (deviceAlerts is IEnumerable<string> strings)
			{
			foreach (var value in strings)
				yield return value;

			yield break;
			}

		if (deviceAlerts is string single)
			yield return single;
		}

	private static void ValidateHistoryArguments (string kind, string? period, HashSet<string> allowedKinds)
		{
		if (string.IsNullOrWhiteSpace (kind))
			throw new ArgumentException ("A history kind is required.", nameof (kind));

		if (!allowedKinds.Contains (kind))
			throw new ArgumentException ($"Invalid history kind '{kind}'. Allowed values: {string.Join (", ", allowedKinds)}.", nameof (kind));

		if (period is not null && !_historyPeriods.Contains (period))
			throw new ArgumentException ($"Invalid history period '{period}'. Allowed values: {string.Join (", ", _historyPeriods)}.", nameof (period));
		}

	private async Task<OperationResponse?> GetOperationAsync (bool force, CancellationToken cancellationToken)
		{
		var payload = await RequireClient ().PollAsync ("/api/operation", force, cancellationToken: cancellationToken).ConfigureAwait (false);
		return JsonHelper.DeserializeOrNull<OperationResponse> (payload);
		}

	/// <summary>Reads identified local fan, temperature and photovoltaic-input diagnostics.</summary>
	/// <param name="force">Bypasses measurement caches without bypassing device backoff.</param>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>Typed diagnostics from available local components.</returns>
	public Task<IReadOnlyList<LocalComponentDiagnostics>> GetLocalComponentDiagnosticsAsync (bool force = false, CancellationToken cancellationToken = default) =>
		RequireTedapiClient ().GetComponentDiagnosticsAsync (force, cancellationToken);

	private PowerwallClientBase RequireClient ()
		{
		_lifetime.CheckRunning ();
		return Volatile.Read (ref _client) ?? throw new InvalidOperationException ("Not connected. Call ConnectAsync before invoking data methods.");
		}

	private PowerwallCloudClient RequireCloudClient () =>
		RequireClient () as PowerwallCloudClient
		?? throw new PowerwallCloudNotImplementedException (
			$"This operation is only available in cloud mode. The active connection mode is '{Mode}'.");

	private PowerwallFleetApiClient RequireFleetApiClient () =>
		RequireClient () as PowerwallFleetApiClient
		?? throw new PowerwallNotSupportedException (
			$"This operation is only available in FleetAPI mode. The active connection mode is '{Mode}'.");

	private IEnergySiteClient RequireEnergySiteClient () =>
		RequireClient () as IEnergySiteClient
		?? throw new PowerwallNotSupportedException (
			$"This operation requires an energy-site-capable backend (cloud or FleetAPI mode). The active connection mode is '{Mode}'.");

	private static PowerwallMode ResolveMode (PowerwallOptions options) =>
		string.IsNullOrWhiteSpace (options.Host) && options.LocalProtocol == PowerwallLocalProtocol.Gateway
			? options.FleetApi ? PowerwallMode.FleetApi : PowerwallMode.Cloud
			: options.CloudMode ? options.FleetApi ? PowerwallMode.FleetApi : PowerwallMode.Cloud : PowerwallMode.Local;

	private void ValidateConfiguration ()
		{
		if (_options.LocalProtocol != PowerwallLocalProtocol.Gateway && (_options.CloudMode || _options.FleetApi))
			{
			throw new PowerwallInvalidConfigurationException ("A local TEDAPI protocol cannot be combined with cloud or Fleet mode.");
			}

		if (!string.IsNullOrWhiteSpace (_options.Host))
			{
			try
				{
				_ = LocalEndpoint.Create (_options.Host);
				}
			catch (ArgumentException exception)
				{
				throw new PowerwallInvalidConfigurationException ("Invalid local gateway hostname or IP address.", exception);
				}
			}
		if (Mode == PowerwallMode.Cloud && !_options.NoCloudTokenPersistence && !Validation.IsValidEmail (_options.Email))
			{
			throw new PowerwallInvalidConfigurationException (
				$"A valid email address is required to run in cloud mode: '{_options.Email}' did not pass validation.");
			}
		}

	private static string StripPort (string host)
		{
		// Only strip a single trailing :port suffix; multi-colon values are IPv6 and must be left intact.
		if (host.Count (static c => c == ':') != 1)
			return host;

		var colon = host.LastIndexOf (':');
		return int.TryParse (host[(colon + 1)..], out _) ? host[..colon] : host;
		}

	/// <summary>
	/// Releases the underlying backend client and associated resources.
	/// </summary>
	public void Dispose ()
		{
		if (Interlocked.Exchange (ref _disposed, 1) != 0)
			return;
		_ = DisposeAfterDrainAsync (_lifetime.Stop ());
		}
	private async Task DisposeAfterDrainAsync (Task drained)
		{
		await drained.ConfigureAwait (false);
		if (Interlocked.Exchange (ref _client, null) is { } client)
			DisposeClient (client);
		}
	private void DisposeClient (PowerwallClientBase client)
		{
		if (client is PowerwallCloudClient cloudClient)
			cloudClient.TokensRefreshed -= OnCloudTokensRefreshed;

		if (client is PowerwallFleetApiClient fleetApiClient)
			fleetApiClient.TokensRefreshed -= OnFleetApiTokensRefreshed;

		if (client is IDisposable disposable)
			disposable.Dispose ();
		}

	private void OnCloudTokensRefreshed (object? sender, CloudTokensRefreshedEventArgs e) =>
		CloudTokensRefreshed?.Invoke (this, e);

	private void OnFleetApiTokensRefreshed (object? sender, FleetApiTokensRefreshedEventArgs e) =>
		FleetApiTokensRefreshed?.Invoke (this, e);
	}

/// <summary>
/// Normalized grid connection status. The integer values match the upstream numeric output
/// (<c>1</c> = Up, <c>0</c> = Down, <c>-1</c> = Syncing).
/// </summary>
public enum GridStatus
	{
	/// <summary>The system is transitioning between grid and island states.</summary>
	Syncing = -1,

	/// <summary>The system is disconnected from the grid (islanded).</summary>
	Down = 0,

	/// <summary>The system is connected to the grid.</summary>
	Up = 1
	}