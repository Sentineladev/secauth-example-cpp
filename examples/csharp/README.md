# SecAuth: exemplo C# para Windows

Cliente de console e classe reutilizável para **WinForms/WPF em .NET moderno**. Usa a API desktop v2 já publicada e não precisa de pacotes NuGet de terceiros. Não é um projeto de .NET Framework antigo.

- Cadastro: usuário, senha e licença.
- Login: usuário e senha. Nenhum e-mail é pedido ou enviado pelo aplicativo.
- Renovação da sessão a cada 30 segundos. O acesso cessa após 90 segundos sem confirmação, antes disso se a licença expirar, e imediatamente em caso de revogação ou versão recusada pelo servidor.

## Rodar

1. Instale o [SDK do .NET 10 para Windows](https://dotnet.microsoft.com/download/dotnet/10.0).
2. No painel SecAuth, abra a sua aplicação e preencha `AppId`, `AppName`, `AppVersion` e `ClientKey` no arquivo [`AppConfig.cs`](AppConfig.cs). Os campos vêm em branco. Não use a **Secret Key** e não publique o arquivo com valores reais.
3. Neste diretório, execute `dotnet run --project SecAuth.Example.csproj`. O console abre direto no menu. Se os campos estiverem em branco, mostra um erro de configuração da API sem enviar requisição. Use uma aplicação e uma licença de teste que você administra.
4. No console: **1. Entrar**, **2. Cadastrar**, **3. Sair**. A opção de cadastro pede a chave de licença. A renovação é automática, e sair encerra a sessão.

## Integrar com WinForms/WPF

Inclua `SecAuthClient.cs` no seu projeto Windows e chame `RegisterAsync(usuario, senha, licenca)`, `LoginAsync(usuario, senha)`, `RefreshAsync()` e `LogoutAsync()` com `await`. Mantenha uma única instância, faça as renovações periódicas como no console e confirme `IsAuthorized` antes de liberar recursos. Encerre o loop de renovação antes de descarregar o cliente. `LogoutAsync()` retorna falso se a sessão local foi encerrada, mas o servidor não confirmou a revogação.

O `device` é o identificador calculado automaticamente pelo aplicativo, não um campo de configuração. Ele é compatível com o exemplo C++ no mesmo Windows e para o mesmo App ID. O valor bruto do Windows não é transmitido. Nada é salvo no disco por padrão. Não coloque chaves reais no GitHub; uma Client Key embutida em um binário distribuído é recuperável. A Secret Key mestra nunca vai para o executável. A validação de licença permanece no servidor.

## Teste sem conta real

`dotnet run --project SecAuth.Example.csproj -- --self-test`

O teste roda com um servidor HTTP simulado, sem rede, e confere o cadastro sem e-mail, as requisições e cabeçalhos, a compatibilidade do dispositivo, o login, a renovação, a expiração e o logout. Não cria usuários, não usa licenças reais e não altera o SecAuth.
