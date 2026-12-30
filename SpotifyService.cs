using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace IllBeats;

internal sealed class SpotifyService
{
    private const int RedirectPort = 43821;
    private const string RedirectUri = "http://127.0.0.1:43821/callback";
    private const string ApiBaseUri = "https://api.spotify.com/v1";
    private const string TokenUri = "https://accounts.spotify.com/api/token";
    private const string AuthorizeUri = "https://accounts.spotify.com/authorize";

    private static readonly HttpClient HttpClient = new();
    private readonly string _tokenPath;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private StoredTokens? _tokens;

    public SpotifyService(string tokenPath)
    {
        _tokenPath = tokenPath;
    }

    public bool HasStoredTokens => _tokens != null || File.Exists(_tokenPath);

    public async Task ConnectAsync(string clientId, CancellationToken cancellationToken = default)
    {
        string state = CreateRandomUrlToken(32);
        string verifier = CreateRandomUrlToken(32);
        string challenge = CreateCodeChallenge(verifier);

        var listener = new TcpListener(IPAddress.Loopback, RedirectPort);
        listener.Start();

        try
        {
            string authorizationUrl = BuildAuthorizationUrl(clientId, state, challenge);
            Process.Start(new ProcessStartInfo(authorizationUrl) { UseShellExecute = true });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));

            string authorizationCode = await ReceiveAuthorizationCodeAsync(
                listener, state, timeout.Token);

            StoredTokens tokens = await ExchangeAuthorizationCodeAsync(
                clientId, authorizationCode, verifier, timeout.Token);

            await _tokenLock.WaitAsync(timeout.Token);
            try
            {
                SaveTokens(tokens);
                _tokens = tokens;
            }
            finally
            {
                _tokenLock.Release();
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    public async Task<SpotifyDevice?> GetActiveDeviceAsync(
        string clientId, CancellationToken cancellationToken = default)
    {
        string accessToken = await GetAccessTokenAsync(clientId, cancellationToken);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, ApiBaseUri + "/me/player/devices");
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await HttpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;

        await EnsureSuccessAsync(response, cancellationToken);

        var result = await response.Content.ReadFromJsonAsync<DevicesResponse>(
            cancellationToken: cancellationToken);

        return result?.Devices?.FirstOrDefault(device => device.IsActive);
    }

    public async Task<SpotifyPlaybackState?> GetPlaybackStateAsync(
        string clientId, CancellationToken cancellationToken = default)
    {
        string accessToken = await GetAccessTokenAsync(clientId, cancellationToken);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, ApiBaseUri + "/me/player");
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await HttpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;

        await EnsureSuccessAsync(response, cancellationToken);

        return await response.Content.ReadFromJsonAsync<SpotifyPlaybackState>(
            cancellationToken: cancellationToken);
    }

    public async Task SetVolumeAsync(
        string clientId,
        SpotifyDevice device,
        int volume,
        CancellationToken cancellationToken = default)
    {
        if (volume is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(volume));

        string accessToken = await GetAccessTokenAsync(clientId, cancellationToken);
        string uri = $"{ApiBaseUri}/me/player/volume?volume_percent={volume}";
        if (!string.IsNullOrWhiteSpace(device.Id))
            uri += "&device_id=" + Uri.EscapeDataString(device.Id);

        using var request = new HttpRequestMessage(HttpMethod.Put, uri);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await HttpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public Task SkipToNextAsync(
        string clientId,
        SpotifyDevice? device,
        CancellationToken cancellationToken = default)
    {
        return SendPlaybackCommandAsync(
            clientId, HttpMethod.Post, "/me/player/next", device, cancellationToken);
    }

    public Task SkipToPreviousAsync(
        string clientId,
        SpotifyDevice? device,
        CancellationToken cancellationToken = default)
    {
        return SendPlaybackCommandAsync(
            clientId, HttpMethod.Post, "/me/player/previous", device, cancellationToken);
    }

    public Task SetPlaybackStateAsync(
        string clientId,
        SpotifyDevice? device,
        bool pause,
        CancellationToken cancellationToken = default)
    {
        string endpoint = pause ? "/me/player/pause" : "/me/player/play";
        return SendPlaybackCommandAsync(
            clientId, HttpMethod.Put, endpoint, device, cancellationToken);
    }

    private async Task SendPlaybackCommandAsync(
        string clientId,
        HttpMethod method,
        string endpoint,
        SpotifyDevice? device,
        CancellationToken cancellationToken)
    {
        string uri = ApiBaseUri + endpoint;
        if (!string.IsNullOrWhiteSpace(device?.Id))
            uri += "?device_id=" + Uri.EscapeDataString(device.Id);

        string accessToken = await GetAccessTokenAsync(clientId, cancellationToken);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await HttpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<string> GetAccessTokenAsync(
        string clientId, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            _tokens ??= LoadTokens();

            if (!_tokens.ClientId.Equals(clientId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Le Client ID a changé. Reconnecte ton compte Spotify.");

            if (_tokens.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(30))
                return _tokens.AccessToken;

            if (string.IsNullOrWhiteSpace(_tokens.RefreshToken))
                throw new InvalidOperationException(
                    "La session Spotify a expiré. Reconnecte ton compte.");

            TokenResponse refreshed = await RequestTokenAsync(
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = _tokens.RefreshToken,
                    ["client_id"] = clientId
                },
                cancellationToken);

            _tokens = new StoredTokens
            {
                ClientId = clientId,
                AccessToken = refreshed.AccessToken,
                RefreshToken = refreshed.RefreshToken ?? _tokens.RefreshToken,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(refreshed.ExpiresIn)
            };

            SaveTokens(_tokens);
            return _tokens.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static async Task<StoredTokens> ExchangeAuthorizationCodeAsync(
        string clientId,
        string authorizationCode,
        string verifier,
        CancellationToken cancellationToken)
    {
        TokenResponse response = await RequestTokenAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = authorizationCode,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier
            },
            cancellationToken);

        if (string.IsNullOrWhiteSpace(response.RefreshToken))
            throw new InvalidOperationException(
                "Spotify n’a pas fourni de jeton de renouvellement. Réessaie l’autorisation.");

        return new StoredTokens
        {
            ClientId = clientId,
            AccessToken = response.AccessToken,
            RefreshToken = response.RefreshToken,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(response.ExpiresIn)
        };
    }

    private static async Task<TokenResponse> RequestTokenAsync(
        Dictionary<string, string> fields,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(fields);
        using var response = await HttpClient.PostAsync(
            TokenUri, content, cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);

        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(
            cancellationToken: cancellationToken);

        if (token == null || string.IsNullOrWhiteSpace(token.AccessToken)
            || token.ExpiresIn <= 0)
        {
            throw new InvalidOperationException(
                "Spotify a renvoyé une réponse d’autorisation invalide.");
        }

        return token;
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        string detail = "";
        try
        {
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);

            if (document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out var message))
                {
                    detail = message.GetString() ?? "";
                }
                else if (error.ValueKind == JsonValueKind.String)
                {
                    detail = error.GetString() ?? "";
                }
            }
        }
        catch (JsonException)
        {
            detail = "";
        }

        string suffix = string.IsNullOrWhiteSpace(detail) ? "" : " : " + detail;
        throw new HttpRequestException(
            $"Spotify a répondu {(int)response.StatusCode} ({response.StatusCode}){suffix}.",
            null,
            response.StatusCode);
    }

    private async Task<string> ReceiveAuthorizationCodeAsync(
        TcpListener listener,
        string expectedState,
        CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(
            stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        string? requestLine = await reader.ReadLineAsync(cancellationToken);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken)))
        {
        }

        string[] requestParts = requestLine?.Split(
            ' ', 3, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();

        if (requestParts.Length < 2 || requestParts[0] != "GET"
            || !(requestParts[1].Equals("/callback", StringComparison.Ordinal)
                || requestParts[1].StartsWith("/callback?", StringComparison.Ordinal)))
        {
            await WriteBrowserResponseAsync(stream, cancellationToken);
            throw new InvalidOperationException("Réponse de redirection Spotify invalide.");
        }

        var callbackUri = new Uri($"http://127.0.0.1:{RedirectPort}{requestParts[1]}");
        var query = ParseQuery(callbackUri.Query);
        await WriteBrowserResponseAsync(stream, cancellationToken);

        if (!query.TryGetValue("state", out string? returnedState)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedState),
                Encoding.UTF8.GetBytes(returnedState)))
        {
            throw new InvalidOperationException(
                "La vérification de sécurité OAuth a échoué. Réessaie la connexion.");
        }

        if (query.TryGetValue("error", out string? error))
            throw new InvalidOperationException("Spotify a refusé l’autorisation : " + error);

        if (!query.TryGetValue("code", out string? code)
            || string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException(
                "Spotify n’a pas renvoyé de code d’autorisation.");
        }

        return code;
    }

    private static async Task WriteBrowserResponseAsync(
        NetworkStream stream, CancellationToken cancellationToken)
    {
        const string body =
            "<!doctype html><meta charset=\"utf-8\"><title>IllBeats</title>" +
            "<p>Autorisation terminée. Tu peux fermer cette fenêtre et revenir à IllBeats.</p>";
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        byte[] headerBytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n");

        await stream.WriteAsync(headerBytes, cancellationToken);
        await stream.WriteAsync(bodyBytes, cancellationToken);
    }

    private void SaveTokens(StoredTokens tokens)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(tokens);
        byte[]? encrypted = null;
        try
        {
            encrypted = ProtectedData.Protect(
                plaintext, optionalEntropy: null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(_tokenPath)!);
            File.WriteAllBytes(_tokenPath, encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted != null)
                CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private StoredTokens LoadTokens()
    {
        if (!File.Exists(_tokenPath))
            throw new InvalidOperationException(
                "Connecte ton compte Spotify avec le bouton prévu à cet effet.");

        byte[] encrypted = File.ReadAllBytes(_tokenPath);
        byte[] plaintext;
        try
        {
            plaintext = ProtectedData.Unprotect(
                encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "Le jeton Spotify local ne peut pas être déchiffré. Reconnecte ton compte.",
                ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
        }

        try
        {
            return JsonSerializer.Deserialize<StoredTokens>(plaintext)
                ?? throw new InvalidOperationException(
                    "Le jeton Spotify local est invalide. Reconnecte ton compte.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "Le jeton Spotify local est invalide. Reconnecte ton compte.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string BuildAuthorizationUrl(
        string clientId, string state, string challenge)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri,
            ["state"] = state,
            ["scope"] = "user-read-playback-state user-modify-playback-state",
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge
        };

        string encodedQuery = string.Join("&", query.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        return AuthorizeUri + "?" + encodedQuery;
    }

    private static Dictionary<string, string> ParseQuery(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in queryString.TrimStart('?').Split(
                     '&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = part.IndexOf('=');
            string key = WebUtility.UrlDecode(
                separator < 0 ? part : part[..separator]) ?? "";
            string value = WebUtility.UrlDecode(
                separator < 0 ? "" : part[(separator + 1)..]) ?? "";
            result[key] = value;
        }

        return result;
    }

    private static string CreateRandomUrlToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string CreateCodeChallenge(string verifier)
    {
        byte[] digest = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(digest)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private sealed class DevicesResponse
    {
        [JsonPropertyName("devices")]
        public List<SpotifyDevice>? Devices { get; set; }
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; } = "";

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    private sealed class StoredTokens
    {
        public string ClientId { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string? RefreshToken { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
    }
}

internal sealed class SpotifyPlaybackState
{
    [JsonPropertyName("is_playing")]
    public bool IsPlaying { get; set; }

    [JsonPropertyName("device")]
    public SpotifyDevice? Device { get; set; }
}

internal sealed class SpotifyDevice
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("is_active")]
    public bool IsActive { get; set; }

    [JsonPropertyName("volume_percent")]
    public int? VolumePercent { get; set; }
}
