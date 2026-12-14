// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Net;

using Wire = TeslaPowerwallLibrary.Tedapi.Protocol.Signed;

namespace TeslaPowerwallLibrary.Tedapi;

/// <summary>Network diagnostics reported by the connected gateway.</summary>
public sealed class LocalNetworkStatus
	{
	internal LocalNetworkStatus (Wire.NetworkingStatusResponse response)
		{
		WiFi = LocalNetworkInterface.FromWire (response.Wifi);
		Ethernet = LocalNetworkInterface.FromWire (response.Eth);
		Cellular = LocalNetworkInterface.FromWire (response.Gsm);
		WiFiSsid = response.WifiConfig?.Ssid is { Length: > 0 } ssid ? ssid : null;
		WiFiSecurityTypeCode = response.WifiConfig?.SecurityType;
		}

	/// <summary>Wi-Fi status, when the gateway reports the interface.</summary>
	/// <value>The Wi-Fi interface snapshot, or <see langword="null"/> when absent.</value>
	public LocalNetworkInterface? WiFi { get; }
	/// <summary>Ethernet status, when the gateway reports the interface.</summary>
	/// <value>The Ethernet interface snapshot, or <see langword="null"/> when absent.</value>
	public LocalNetworkInterface? Ethernet { get; }
	/// <summary>Cellular status, when the gateway reports the interface.</summary>
	/// <value>The cellular interface snapshot, or <see langword="null"/> when absent.</value>
	public LocalNetworkInterface? Cellular { get; }
	/// <summary>The configured Wi-Fi network name, when reported.</summary>
	/// <value>The nonempty SSID, or <see langword="null"/> when the gateway omits it.</value>
	public string? WiFiSsid { get; }
	/// <summary>The gateway's Wi-Fi security type code, when reported.</summary>
	/// <value>The firmware code for Wi-Fi security, or <see langword="null"/> when the gateway omits the Wi-Fi configuration.</value>
	public int? WiFiSecurityTypeCode { get; }
	}

/// <summary>Connectivity and addressing for a gateway interface.</summary>
public sealed class LocalNetworkInterface
	{
	private LocalNetworkInterface (Wire.NetworkInterface value)
		{
		IsEnabled = value.Enabled;
		IsDefaultRoute = value.ActiveRoute;
		HasPhysicalConnection = value.ConnectivityStatus?.ConnectedPhysical;
		HasInternetConnection = value.ConnectivityStatus?.ConnectedInternet;
		CanReachTesla = value.ConnectivityStatus?.ConnectedTesla;
		SignalStrengthPercent = value.ConnectivityStatus?.Rssi?.SignalStrengthPercent is uint percent && percent <= 100
			? (int)percent : null;
		SignalStrengthDbm = value.ConnectivityStatus?.Rssi?.Value;
		SignalToNoiseRatioDb = value.ConnectivityStatus?.Snr;
		DeviceStateCode = value.DeviceState;
		DeviceStateReasonCode = value.DeviceStateReason;
		MacAddress = value.MacAddress.IsEmpty ? null : BitConverter.ToString (value.MacAddress.ToByteArray ()).Replace ('-', ':').ToLowerInvariant ();
		IPv4 = value.Ipv4Config is { } ipv4 ? new LocalNetworkIPv4Configuration (ipv4) : null;
		}

	internal static LocalNetworkInterface? FromWire (Wire.NetworkInterface? value) => value is null ? null : new (value);

	/// <summary>Whether the gateway has enabled this interface.</summary>
	/// <value><see langword="true"/> when the interface is enabled.</value>
	public bool IsEnabled { get; }
	/// <summary>Whether the interface carries the gateway's default route.</summary>
	/// <value><see langword="true"/> when the gateway marks this interface as its active route.</value>
	public bool IsDefaultRoute { get; }
	/// <summary>Whether the physical link or wireless association is up, when reported.</summary>
	/// <value>The gateway's link or association flag, or <see langword="null"/> when connectivity status is unavailable.</value>
	public bool? HasPhysicalConnection { get; }
	/// <summary>Whether the gateway reports internet connectivity on this interface.</summary>
	/// <value>The reported internet connectivity flag, or <see langword="null"/> when connectivity status is unavailable.</value>
	public bool? HasInternetConnection { get; }
	/// <summary>Whether the gateway can reach Tesla on this interface, when reported.</summary>
	/// <value>The reported Tesla connectivity flag, or <see langword="null"/> when connectivity status is unavailable.</value>
	public bool? CanReachTesla { get; }
	/// <summary>The reported signal strength percentage, when available.</summary>
	/// <value>A percentage from 0 through 100, or <see langword="null"/> when unavailable or outside that range.</value>
	public int? SignalStrengthPercent { get; }
	/// <summary>The reported received signal strength in dBm, when available.</summary>
	/// <value>The reported signal value in dBm, or <see langword="null"/> when signal readings are absent.</value>
	public int? SignalStrengthDbm { get; }
	/// <summary>The reported signal to noise ratio in dB, when available.</summary>
	/// <value>The reported ratio in dB, or <see langword="null"/> when connectivity status is unavailable.</value>
	public int? SignalToNoiseRatioDb { get; }
	/// <summary>The firmware's interface state code.</summary>
	/// <value>The numeric interface state returned by the gateway.</value>
	public int DeviceStateCode { get; }
	/// <summary>The firmware's reason code for the interface state.</summary>
	/// <value>The numeric reason returned by the gateway for the interface state.</value>
	public int DeviceStateReasonCode { get; }
	/// <summary>The interface MAC address, when reported.</summary>
	/// <value>A lowercase, colon-delimited address, or <see langword="null"/> when absent.</value>
	public string? MacAddress { get; }
	/// <summary>The reported IPv4 configuration, when available.</summary>
	/// <value>The IPv4 configuration snapshot, or <see langword="null"/> when absent.</value>
	public LocalNetworkIPv4Configuration? IPv4 { get; }
	}

/// <summary>IPv4 configuration reported for a gateway interface.</summary>
public sealed class LocalNetworkIPv4Configuration
	{
	internal LocalNetworkIPv4Configuration (Wire.NetworkIpv4 ipv4)
		{
		IsDhcpEnabled = ipv4.DhcpEnabled;
		Address = AddressFromWire (ipv4.Address);
		SubnetMask = AddressFromWire (ipv4.SubnetMask);
		Gateway = AddressFromWire (ipv4.Gateway);
		DnsServers = Array.AsReadOnly (ipv4.Dns.Where (static address => address != 0)
			.Select (static address => AddressFromWire (address)!).ToArray ());
		}

	/// <summary>Whether the interface uses DHCP.</summary>
	/// <value><see langword="true"/> when the gateway reports DHCP enabled for IPv4.</value>
	public bool IsDhcpEnabled { get; }
	/// <summary>The IPv4 address, when assigned.</summary>
	/// <value>The dotted-decimal address, or <see langword="null"/> when unassigned.</value>
	public string? Address { get; }
	/// <summary>The IPv4 subnet mask, when assigned.</summary>
	/// <value>The dotted-decimal subnet mask, or <see langword="null"/> when unassigned.</value>
	public string? SubnetMask { get; }
	/// <summary>The IPv4 gateway, when assigned.</summary>
	/// <value>The dotted-decimal gateway address, or <see langword="null"/> when unassigned.</value>
	public string? Gateway { get; }
	/// <summary>The addresses of the DNS servers reported by the gateway.</summary>
	/// <value>A read-only list of reported DNS addresses, excluding unassigned entries.</value>
	public IReadOnlyList<string> DnsServers { get; }

	private static string? AddressFromWire (uint value) => value == 0 ? null :
		new IPAddress ([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]).ToString ();
	}
