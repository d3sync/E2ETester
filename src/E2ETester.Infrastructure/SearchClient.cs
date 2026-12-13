using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed class SearchClient : IDisposable
{
    private readonly HttpClient client;
    private readonly X509Certificate2? ca;
    private string? rejectedFingerprint;

    public static Uri Validate(SearchConnection profile,IReadOnlyList<string> blocked)
    {
        if (string.IsNullOrWhiteSpace(profile.Alias) || !Uri.TryCreate(profile.Url,UriKind.Absolute,out var url) ||
            url.Scheme is not ("http" or "https") || url.PathAndQuery != "/" || url.Fragment.Length != 0 || url.UserInfo.Length != 0 ||
            url.Scheme == "http" && (!url.IsLoopback && !profile.AllowHttp || profile.CertificateFingerprint.Length != 0 || profile.CaFile.Length != 0))
            throw new InvalidOperationException("Set an HTTPS origin. Non-local HTTP needs explicit confirmation.");
        if (profile.Authentication is not ("none" or "basic" or "apiKey") ||
            profile.Authentication == "basic" && (string.IsNullOrWhiteSpace(profile.Username) || profile.Username.Contains(':')))
            throw new InvalidOperationException("Check the OpenSearch authentication settings.");
        if (profile.CertificateFingerprint.Length > 0 && (profile.CaFile.Length > 0 ||
            !Regex.IsMatch(profile.CertificateFingerprint,@"\A[0-9A-Fa-f]{64}\z")))
            throw new InvalidOperationException("Select one CA file or a SHA-256 certificate fingerprint.");
        if (profile.WritablePatterns.Any(p => !Regex.IsMatch(p,@"\A[a-z0-9*][a-z0-9._*-]{0,254}\z") || p.All(c => c=='*')))
            throw new InvalidOperationException("Use index patterns with a literal prefix or suffix. A wildcard alone is forbidden.");
        if (profile.AllowSeeding && (blocked.Any(s => string.Equals(s.Trim().TrimEnd('.'),url.IdnHost.TrimEnd('.'),StringComparison.OrdinalIgnoreCase)) ||
            Regex.IsMatch(url.IdnHost,@"(^|[^a-z])prod(uction)?([^a-z]|$)",RegexOptions.IgnoreCase)))
            throw new InvalidOperationException("OpenSearch seeding is disabled on this host.");
        return url;
    }

    public static void Writable(SearchConnection profile,IReadOnlyList<string> blocked,string index)
    {
        Validate(profile,blocked);
        SearchPlans.Concrete(index);
        if (!profile.AllowSeeding || !profile.WritablePatterns.Any(p =>
            Regex.IsMatch(index,@"\A"+Regex.Escape(p).Replace(@"\*",".*")+@"\z",RegexOptions.NonBacktracking)))
            throw new InvalidOperationException("seeding_not_permitted: Enable Allow seeding and match a writable index pattern.");
    }

    public SearchClient(SearchConnection profile,string secret,IReadOnlyList<string> blocked,int timeoutSeconds=35)
    {
        var url = Validate(profile,blocked);
        if (profile.Authentication != "none" && string.IsNullOrEmpty(secret)) throw new InvalidOperationException("Missing local OpenSearch credentials.");
        if (profile.CaFile.Length > 0) ca = X509Certificate2.CreateFromPem(File.ReadAllText(profile.CaFile));
        var handler = new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false };
        handler.ServerCertificateCustomValidationCallback = (_,certificate,chain,errors) =>
        {
            if (certificate == null) return false;
            var hash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (profile.CertificateFingerprint.Length > 0)
            {
                if (hash.Equals(profile.CertificateFingerprint,StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (ca == null && errors == SslPolicyErrors.None) return true;
            else if (ca != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0)
            {
                using var custom = new X509Chain();
                custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                custom.ChainPolicy.CustomTrustStore.Add(ca);
                if (chain != null) foreach (var item in chain.ChainElements) custom.ChainPolicy.ExtraStore.Add(item.Certificate);
                if (custom.Build(certificate)) return true;
            }
            rejectedFingerprint = hash;
            return false;
        };
        client = new(handler) { BaseAddress=url, Timeout=TimeSpan.FromSeconds(timeoutSeconds), MaxResponseContentBufferSize=16*1024*1024 };
        if (profile.Authentication == "basic")
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(profile.Username+":"+secret)));
        if (profile.Authentication == "apiKey") client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("ApiKey",secret);
    }

    internal async Task<JsonObject?> Send(HttpMethod method,string path,CancellationToken token,object? body=null,bool missing=false)
    {
        using var request = new HttpRequestMessage(method,path);
        if (body != null) request.Content = body is string lines ? new StringContent(lines,Encoding.UTF8,"application/x-ndjson") :
            new StringContent(System.Text.Json.JsonSerializer.Serialize(body),Encoding.UTF8,"application/json");
        try
        {
            using var response = await client.SendAsync(request,token);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(token))?.AsObject();
            if (missing && response.StatusCode == HttpStatusCode.NotFound && (json?["found"]?.GetValue<bool>() == false ||
                json?["result"]?.ToString() == "not_found" || json?["error"]?["type"]?.ToString() == "index_not_found_exception")) return null;
            if (!response.IsSuccessStatusCode || json == null || json["timed_out"]?.GetValue<bool>() == true ||
                json["_shards"]?["failed"]?.GetValue<int>() > 0)
                throw new InvalidOperationException($"OpenSearch operation failed (HTTP {(int)response.StatusCode}).");
            return json;
        }
        catch (HttpRequestException)
        {
            if (rejectedFingerprint != null) throw new SearchCertificateException(rejectedFingerprint);
            throw new InvalidOperationException("OpenSearch connection failed. Check connectivity and TLS settings.");
        }
    }

    public async Task<(string Name,string Version,string Id)> TestAsync(CancellationToken token)
    {
        var root = (await Send(HttpMethod.Get,"/",token))!;
        return (root["cluster_name"]!.GetValue<string>(),root["version"]!["number"]!.GetValue<string>(),root["cluster_uuid"]!.GetValue<string>());
    }
    public void Dispose() { client.Dispose(); ca?.Dispose(); }
}

public sealed class SearchCertificateException(string fingerprint) :
    Exception("Server certificate not trusted. Verify the SHA-256 fingerprint independently before accepting it: "+fingerprint)
{
    public string Fingerprint => fingerprint;
}
