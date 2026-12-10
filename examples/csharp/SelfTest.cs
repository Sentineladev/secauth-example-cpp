using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SecAuth;

internal static class SelfTest
{
    private const string AppId = "507f1f77bcf86cd799439011";
    private const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string AppName = "Aplicação São João";
    private const string ClientKey = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
        public override long GetTimestamp() => ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(int seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class MockServer(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => respond(request);
    }

    private static void Expect(bool value, string label)
    {
        if (!value) throw new InvalidOperationException("Teste falhou: " + label);
    }

    public static async Task<int> RunAsync()
    {
        var clock = new Clock();
        var calls = new List<string>();
        int remaining = 600;
        bool offline = false;
        HttpStatusCode? reject = null;
        string current = "synthetic-initial";
        var handler = new MockServer(async request =>
        {
            Expect(request.RequestUri!.Host == "api.getsecauth.com" && request.RequestUri.Scheme == "https", "HTTPS fixo");
            string action = request.RequestUri.Segments[^1];
            calls.Add(action);
            Expect(request.Headers.GetValues("X-Desktop-Key").Single() == ClientKey, "Client Key");
            Expect(request.Headers.GetValues("X-Client-Version").Single() == "1.0.0", "versão");
            Expect(request.Headers.GetValues("X-Client-App-Fingerprint").Single() == "c91185a8c863cec2edb20e5867ef038d4b32eb871341cef64b530ab03c57104b", "nome UTF-8");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = json.RootElement;
            Expect(!body.TryGetProperty("email", out _), "nenhum e-mail no payload");
            if (action is "register" or "login")
            {
                Expect(request.Headers.Authorization is null, "sem bearer no cadastro e login");
                Expect(body.GetProperty("appId").GetString() == AppId && body.GetProperty("device").GetString() == Device, "app e dispositivo");
                Expect(body.GetProperty("username").GetString() == "fixture" && body.GetProperty("password").GetString() == "fixture-only!", "credenciais fictícias");
                Expect(body.TryGetProperty("license", out _) == (action == "register"), "licença só no cadastro");
            }
            else
            {
                Expect(request.Headers.Authorization?.Scheme == "Bearer" &&
                    request.Headers.Authorization?.Parameter == current, "sessão corrente");
                Expect(!body.EnumerateObject().Any(), "sem parâmetros de sessão no corpo");
            }
            if (offline) throw new HttpRequestException("fixture offline");
            if (reject is { } status) return new HttpResponseMessage(status);
            if (action is "register" or "logout") return Response(new { success = true });
            current = action == "login" ? "synthetic-initial" : "synthetic-refresh";
            return Response(new { success = true, token = current, profile = new {
                username = "fixture", expiresAt = clock.GetUtcNow().AddSeconds(remaining), remainingSeconds = remaining
            } });
        });
        using var client = new SecAuthClient(AppId.ToUpperInvariant(), AppName, "1.0.0", ClientKey, Device, handler, clock);
        Expect(SecAuthClient.DeriveDeviceId(AppId.ToUpperInvariant(), "01234567-89ab-cdef-0123-456789abcdef") ==
            "861209ff1fdd280fd855a14f1daecd181aa5da695e305bc68f226c65ef39a25a", "compatibilidade do identificador com C++");

        await client.RegisterAsync("fixture", "fixture-only!", "fixture-license");
        Expect(!client.HasSession, "cadastro separado da autenticação");
        await client.LoginAsync("fixture", "fixture-only!");
        Expect(client.IsAuthorized, "login");
        clock.Advance(30);
        await client.RefreshAsync();
        clock.Advance(89);
        offline = true;
        try { await client.RefreshAsync(); throw new Exception("falha de rede esperada"); }
        catch (HttpRequestException) { }
        Expect(client.IsAuthorized, "janela curta após falha temporária");
        clock.Advance(1);
        Expect(!client.IsAuthorized, "expira aos 90 segundos");
        offline = false;
        await client.RefreshAsync();
        Expect(client.IsAuthorized, "recupera ao confirmar no servidor");
        foreach (var denied in new[] {HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.UpgradeRequired})
        {
            reject = denied;
            try { await client.RefreshAsync(); throw new Exception("recusa esperada"); }
            catch (SecAuthException e) when (e.Status == denied) { }
            Expect(!client.IsAuthorized && !client.HasSession, "recusa invalida imediatamente");
            reject = null;
            await client.LoginAsync("fixture", "fixture-only!");
        }
        Expect(await client.LogoutAsync() && !client.HasSession, "logout confirmado");
        remaining = 5;
        await client.LoginAsync("fixture", "fixture-only!");
        clock.Advance(5);
        Expect(!client.IsAuthorized, "licença pode expirar antes da janela");
        offline = true;
        Expect(!await client.LogoutAsync() && !client.HasSession, "logout local mesmo sem confirmação");
        Expect(calls[0] == "register" && calls[^1] == "logout", "fluxo executado");
        Console.WriteLine("OK: cadastro sem e-mail, login, renovação, revogação, expiração e compatibilidade com C++.");
        return 0;

        static HttpResponseMessage Response(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
