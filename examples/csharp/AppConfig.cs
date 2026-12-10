namespace SecAuth;

internal static class AppConfig
{
    // Preencha no seu projeto local (valores do painel). Não versione chaves reais.
    internal const string AppId = "";
    internal const string AppName = "";
    internal const string AppVersion = "";
    internal const string ClientKey = "";

    internal static bool IsConfigured => new[] { AppId, AppName, AppVersion, ClientKey }
        .All(value => !string.IsNullOrWhiteSpace(value));

    // Device não é configuração: SecAuthClient calcula a identificação do PC em execução.
}
