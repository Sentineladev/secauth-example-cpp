using System.Net;
using System.Text.Json;
using SecAuth;

if (args is ["--self-test"]) return await SelfTest.RunAsync();
if (!AppConfig.IsConfigured)
{
    Console.Error.WriteLine("Erro de configuração da API: preencha AppId, AppName, AppVersion e ClientKey em AppConfig.cs.");
    return 1;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("O exemplo interativo usa o identificador de dispositivo do Windows.");
    return 1;
}

try
{
    using var client = new SecAuthClient(
        AppConfig.AppId, AppConfig.AppName, AppConfig.AppVersion, AppConfig.ClientKey);
    using var stop = new CancellationTokenSource();
    var refresh = RefreshInBackgroundAsync(client, stop.Token);
    try
    {
        while (true)
        {
            Console.WriteLine("\nSecAuth\n1. Entrar\n2. Cadastrar\n3. Sair");
            Console.Write("Escolha uma opção: ");
            try
            {
                switch (Console.ReadLine()?.Trim())
                {
                    case "1":
                        await client.LoginAsync(Read("Usuário: "), ReadSecret("Senha: "));
                        Console.WriteLine(client.IsAuthorized ? "Sessão autorizada." : "Sessão não autorizada.");
                        break;
                    case "2":
                        await client.RegisterAsync(Read("Usuário: "), ReadSecret("Senha: "), ReadSecret("Digite sua chave de licença: "));
                        Console.WriteLine("Cadastro concluído. Entre pela opção 1.");
                        break;
                    case "3":
                    case null:
                        return 0;
                    default:
                        Console.WriteLine("Opção inválida.");
                        break;
                }
            }
            catch (Exception e) when (e is SecAuthException or InvalidOperationException or ArgumentException)
            { Console.Error.WriteLine(e.Message); }
            catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException)
            { Console.Error.WriteLine("Não consegui confirmar a operação com o SecAuth."); }
        }
    }
    finally
    {
        await stop.CancelAsync();
        try { await refresh; }
        catch (OperationCanceledException) { }
        if (!await client.LogoutAsync()) Console.Error.WriteLine("Revogação no servidor não confirmada.");
    }
}
catch (Exception e) when (e is InvalidOperationException or ArgumentException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static string Read(string label)
{
    Console.Write(label);
    return Console.ReadLine() ?? throw new InvalidOperationException("Entrada encerrada.");
}

static string ReadSecret(string label)
{
    if (Console.IsInputRedirected) throw new InvalidOperationException("Use um terminal interativo para informar credenciais.");
    Console.Write(label);
    var chars = new List<char>(128);
    try
    {
        for (;;)
        {
            var entry = Console.ReadKey(intercept: true);
            if (entry.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(chars)); }
            if (entry.Key == ConsoleKey.Backspace)
            {
                if (chars.Count > 0) { chars[^1] = '\0'; chars.RemoveAt(chars.Count - 1); }
                continue;
            }
            if (!char.IsControl(entry.KeyChar) && chars.Count < 256) chars.Add(entry.KeyChar);
        }
    }
    finally { System.Runtime.InteropServices.CollectionsMarshal.AsSpan(chars).Clear(); }
}

static async Task RefreshInBackgroundAsync(SecAuthClient client, CancellationToken ct)
{
    using var tick = new PeriodicTimer(TimeSpan.FromSeconds(30));
    while (await tick.WaitForNextTickAsync(ct))
    {
        if (!client.HasSession) continue;
        try { await client.RefreshAsync(ct); }
        catch (Exception e) when (e is SecAuthException or HttpRequestException or JsonException or InvalidOperationException ||
            (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Failed checks never prolong the 90-second window. A hard rejection clears the session.
        }
    }
}
