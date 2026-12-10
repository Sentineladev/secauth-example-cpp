using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SecAuth;

public sealed record Profile(string Username, DateTimeOffset? ActivatedAt, DateTimeOffset ExpiresAt, int RemainingSeconds);

public sealed class SecAuthException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    internal bool EndsSession => (int)Status is 401 or 403 or 426;
}

public sealed class SecAuthClient : IDisposable
{
    private static readonly Uri Api = new("https://api.getsecauth.com/api/desktop/v2/");
    private readonly HttpClient http;
    private readonly SemaphoreSlim gate = new(1);
    private readonly string appId, device, clientKey, fingerprint, version;
    private readonly TimeProvider time;
    private Session? session;
    private sealed record Session(string Token, Profile Profile, long Confirmed, TimeSpan Lease);
    private sealed record ApiResult(bool Success, string? Token, Profile? Profile);
    private static readonly TimeSpan MaxOffline = TimeSpan.FromSeconds(90);

    [SupportedOSPlatform("windows")]
    public SecAuthClient(string appId, string appName, string version, string clientKey)
        : this(appId, appName, version, clientKey, WindowsDeviceId(appId),
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, TimeProvider.System) {}

    internal SecAuthClient(string appId, string appName, string version, string clientKey, string device,
        HttpMessageHandler handler, TimeProvider time)
    {
        this.appId = NormalizeAppId(appId);
        if (string.IsNullOrWhiteSpace(appName) || Encoding.UTF8.GetByteCount(appName) > 400)
            throw new ArgumentException("Informe o nome exato da aplicação.");
        if (!Regex.IsMatch(version, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,31}\z"))
            throw new ArgumentException("Versão da aplicação inválida.");
        if (!Regex.IsMatch(clientKey, @"\A[0-9a-f]{64}\z"))
            throw new ArgumentException("Informe a Client Key, não a Secret Key.");
        if (!Regex.IsMatch(device, @"\A[0-9a-f]{64}\z")) throw new ArgumentException("Dispositivo inválido.");
        this.version = version;
        this.clientKey = clientKey;
        this.device = device;
        this.time = time;
        fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(appName)));
        http = new HttpClient(handler) {
            BaseAddress = Api, Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 64 * 1024
        };
    }

    private static string NormalizeAppId(string value) =>
        Regex.IsMatch(value, @"\A[0-9a-fA-F]{24}\z") ? value.ToLowerInvariant()
            : throw new ArgumentException("App ID inválido.");

    [SupportedOSPlatform("windows")]
    private static string WindowsDeviceId(string appId)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var crypto = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        var guid = crypto?.GetValue("MachineGuid") as string;
        if (string.IsNullOrEmpty(guid)) throw new InvalidOperationException("Não foi possível identificar o dispositivo.");
        return DeriveDeviceId(appId, guid);
    }

    internal static string DeriveDeviceId(string appId, string machineGuid)
    {
        // Matches the public C++ client: lower-case ASCII app ID + UTF-16LE GUID, without NUL.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes(NormalizeAppId(appId)));
        hash.AppendData(Encoding.Unicode.GetBytes(machineGuid));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private void SetSession(Session? state) => Volatile.Write(ref session, state);
    private Session? Snapshot => Volatile.Read(ref session);
    public bool HasSession => Snapshot is not null;
    public bool IsAuthorized => Snapshot is { } s &&
        time.GetElapsedTime(s.Confirmed) < s.Lease && time.GetUtcNow() < s.Profile.ExpiresAt;

    public async Task RegisterAsync(string username, string password, string license, CancellationToken ct = default)
    {
        await SendAsync("register", new { appId, device, username, password, license }, null, ct)
            .ConfigureAwait(false);
    }

    public async Task<Profile> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrEmpty(password);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await LogoutCoreAsync(ct).ConfigureAwait(false))
                throw new HttpRequestException("A sessão anterior foi limpa aqui, mas a revogação no servidor não foi confirmada.");
            var result = await SendAsync("login", new { appId, device, username, password }, null, ct)
                .ConfigureAwait(false);
            return SaveAuthorization(result);
        }
        finally { gate.Release(); }
    }

    public async Task<Profile> RefreshAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var s = Snapshot ?? throw new InvalidOperationException("Faça login para continuar.");
            try { return SaveAuthorization(await SendAsync("session", new { }, s.Token, ct).ConfigureAwait(false)); }
            catch (SecAuthException error) when (error.EndsSession) { SetSession(null); throw; }
        }
        finally { gate.Release(); }
    }

    public async Task<bool> LogoutAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await LogoutCoreAsync(ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<bool> LogoutCoreAsync(CancellationToken ct)
    {
        var prior = Snapshot;
        SetSession(null);
        if (prior is null) return true;
        try { await SendAsync("logout", new { }, prior.Token, ct).ConfigureAwait(false); return true; }
        catch (SecAuthException e) when (e.Status == HttpStatusCode.Unauthorized) { return true; }
        catch (Exception e) when (e is HttpRequestException or SecAuthException or System.Text.Json.JsonException ||
            (e is OperationCanceledException && !ct.IsCancellationRequested)) { return false; }
    }

    private Profile SaveAuthorization(ApiResult result)
    {
        if (string.IsNullOrWhiteSpace(result.Token) || result.Profile is not { } profile ||
            string.IsNullOrWhiteSpace(profile.Username) || profile.RemainingSeconds <= 0 ||
            profile.ExpiresAt <= time.GetUtcNow())
        {
            SetSession(null);
            throw new InvalidOperationException("Resposta de autorização inválida.");
        }
        SetSession(new Session(result.Token, profile, time.GetTimestamp(),
            TimeSpan.FromSeconds(Math.Min(profile.RemainingSeconds, MaxOffline.TotalSeconds))));
        return profile;
    }

    private async Task<ApiResult> SendAsync(string endpoint, object body, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Desktop-Key", clientKey);
        request.Headers.Add("X-Client-Version", version);
        request.Headers.Add("X-Client-App-Fingerprint", fingerprint);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new SecAuthException(response.StatusCode,
            (int)response.StatusCode switch
            {
                400 => "Confira os campos informados.",
                401 => "Credenciais inválidas ou sessão encerrada.",
                403 => "Acesso recusado. Confira a licença, o dispositivo e a Client Key.",
                409 => "Usuário já cadastrado.",
                426 => "Atualize o aplicativo para a versão exigida no painel.",
                429 => "Muitas tentativas. Aguarde antes de tentar de novo.",
                _ => "SecAuth indisponível ou resposta inesperada."
            });
        var result = await response.Content.ReadFromJsonAsync<ApiResult>(cancellationToken: ct).ConfigureAwait(false);
        return result is { Success: true } ? result
            : throw new InvalidOperationException("O SecAuth não confirmou a operação.");
    }

    // Call LogoutAsync first and stop any refresh loop before disposing.
    public void Dispose() { SetSession(null); http.Dispose(); gate.Dispose(); }
}
