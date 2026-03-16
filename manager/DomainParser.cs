using Nager.PublicSuffix;
using Nager.PublicSuffix.RuleProviders;

namespace WorkspaceBrowser.Manager;

/// <summary>
/// Extracts the eTLD+1 (registrable domain) from URLs and hostnames.
/// Uses Nager.PublicSuffix for correct handling of .co.uk, .com.au, .github.io, etc.
/// Downloads the public suffix list on first run and caches it locally.
/// </summary>
public class DomainParser
{
	private readonly Nager.PublicSuffix.DomainParser _parser;

	private static readonly string CachePath = Path.Combine(
		Path.GetTempPath(), "nager-public-suffix", "public_suffix_list.dat");

	private const string PublicSuffixListUrl =
		"https://publicsuffix.org/list/public_suffix_list.dat";

	public DomainParser()
	{
		EnsurePublicSuffixList();
		var provider = new LocalFileRuleProvider(CachePath);
		provider.BuildAsync().GetAwaiter().GetResult();
		_parser = new Nager.PublicSuffix.DomainParser(provider);
	}

	/// <summary>
	/// Extracts the eTLD+1 from a full URL string.
	/// Returns the registrable domain (e.g., "google.com" from "https://mail.google.com/path").
	/// Returns the hostname as-is for IP addresses or unparseable inputs.
	/// </summary>
	public string GetDomain(string url)
	{
		try
		{
			var uri = new Uri(url);
			return GetDomainFromHost(uri.Host);
		}
		catch
		{
			return url;
		}
	}

	/// <summary>
	/// Extracts the eTLD+1 from a hostname.
	/// Returns the registrable domain (e.g., "google.com" from "mail.google.com").
	/// Returns the hostname as-is for IP addresses or localhost.
	/// </summary>
	public string GetDomainFromHost(string host)
	{
		if (System.Net.IPAddress.TryParse(host, out _))
			return host;
		if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
			return host;

		try
		{
			var info = _parser.Parse(host);
			if (info?.RegistrableDomain != null)
				return info.RegistrableDomain.ToLowerInvariant();
		}
		catch { }

		return host.ToLowerInvariant();
	}

	/// <summary>
	/// Downloads the public suffix list if not cached or if cache is older than 7 days.
	/// </summary>
	private static void EnsurePublicSuffixList()
	{
		var dir = Path.GetDirectoryName(CachePath)!;
		if (!Directory.Exists(dir))
			Directory.CreateDirectory(dir);

		// Use cached file if fresh enough (< 7 days old)
		if (File.Exists(CachePath) && File.GetLastWriteTimeUtc(CachePath) > DateTime.UtcNow.AddDays(-7))
			return;

		try
		{
			using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
			var data = http.GetStringAsync(PublicSuffixListUrl).GetAwaiter().GetResult();
			File.WriteAllText(CachePath, data);
			Console.WriteLine($"[domain-parser] Downloaded public suffix list ({data.Length:N0} bytes)");
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[domain-parser] Could not download public suffix list: {ex.Message}");
			if (!File.Exists(CachePath))
			{
				// No cached file at all — write a minimal fallback so LocalFileRuleProvider doesn't crash
				File.WriteAllText(CachePath, "com\norg\nnet\nio\nnl\nco.uk\ncom.au\ngithub.io\n");
				Console.WriteLine("[domain-parser] Using minimal fallback rules");
			}
		}
	}
}
