# EfLint

[![NuGet](https://img.shields.io/nuget/v/EfLint.svg)](https://www.nuget.org/packages/EfLint)
[![CI](https://github.com/hadagalberto/eflint/actions/workflows/ci.yml/badge.svg)](https://github.com/hadagalberto/eflint/actions/workflows/ci.yml)

Analisadores e correções Roslyn que detectam problemas de performance, correção e segurança
do Entity Framework Core em tempo de compilação. Funciona no Visual Studio, Rider, VS Code e
`dotnet build`; publicado como um único pacote NuGet de analisador.

## Instalação

O EfLint está no NuGet.org como [`EfLint`](https://www.nuget.org/packages/EfLint). Adicione-o
ao projeto que você quer analisar:

```shell
dotnet add package EfLint
```

O pacote só adiciona analisadores e correções: é uma dependência de desenvolvimento, então não
adiciona referência em tempo de execução nem passa para os projetos que consomem o seu.

### Gerando a partir do código-fonte

Para testar mudanças que ainda não foram publicadas, gere o pacote a partir do código-fonte e
instale-o a partir de uma pasta local:

```shell
git clone https://github.com/hadagalberto/eflint.git
dotnet pack eflint/src/EfLint.Package/EfLint.Package.csproj -c Release -o ./eflint-packages
cd caminho/para/SeuProjeto
dotnet add package EfLint --source caminho/para/eflint-packages
```

O NuGet guarda em cache cada pacote por id e versão. Depois de atualizar o repositório,
gere o pacote com uma nova versão. Execute `dotnet pack` no mesmo diretório da primeira
vez e `dotnet add package` no diretório do seu projeto.

```shell
dotnet pack eflint/src/EfLint.Package/EfLint.Package.csproj -c Release -o ./eflint-packages -p:VersionSuffix=local.2
dotnet add package EfLint --source caminho/para/eflint-packages --version 0.1.0-local.2
```

### Desligando o EfLint

O pacote importa a propriedade de build `EfLintEnabled` (padrão `true`). Defina-a como
`false` para remover os analisadores do EfLint de um build sem desinstalar o pacote, por
exemplo em um `Directory.Build.props` ou na linha de comando:

```shell
dotnet build -p:EfLintEnabled=false
```

## Regras

| ID | Categoria | Descrição | Correção | Documentação |
| --- | --- | --- | --- | --- |
| EFL1001 | Performance | Consulta materializada antes de filtro ou projeção | ✅ | [EFL1001](docs/rules/EFL1001.md) |
| EFL1002 | Performance | `Count()` comparado com zero/um em vez de `Any()` | ✅ | [EFL1002](docs/rules/EFL1002.md) |
| EFL1003 | Performance | Consulta somente leitura sem `AsNoTracking()` | ✅ | [EFL1003](docs/rules/EFL1003.md) |
| EFL1004 | Performance | Possível padrão N+1 em loop | — | [EFL1004](docs/rules/EFL1004.md) |
| EFL1005 | Performance | `First`/`FirstOrDefault` ou `Last`/`LastOrDefault` sem `OrderBy` (síncrono ou assíncrono) | — | [EFL1005](docs/rules/EFL1005.md) |
| EFL1006 | Performance | `Skip`/`Take` sem `OrderBy` | — | [EFL1006](docs/rules/EFL1006.md) |
| EFL1007 | Performance | `SaveChanges` dentro de loop | ✅ | [EFL1007](docs/rules/EFL1007.md) |
| EFL1008 | Performance | Entidade carregada apenas para excluir ou atualizar | — | [EFL1008](docs/rules/EFL1008.md) |
| EFL1009 | Performance | Coleção grande em memória usada com `Contains` em consulta | — | [EFL1009](docs/rules/EFL1009.md) |
| EFL1010 | Performance | Múltiplos `Include`s de coleção sem `AsSplitQuery()` | ✅ | [EFL1010](docs/rules/EFL1010.md) |
| EFL2001 | Correção | Operação síncrona do EF dentro de um método `async` | ✅ | [EFL2001](docs/rules/EFL2001.md) |
| EFL2002 | Correção | Operação assíncrona do EF ignora um `CancellationToken` disponível | ✅ | [EFL2002](docs/rules/EFL2002.md) |
| EFL2003 | Correção | Método de usuário não traduzível em lambda de consulta EF | — | [EFL2003](docs/rules/EFL2003.md) |
| EFL2004 | Correção | `DbContext` capturado por lambda `Parallel`/`Task.WhenAll` | — | [EFL2004](docs/rules/EFL2004.md) |
| EFL2005 | Correção | `DbContext` registrado como singleton | — | [EFL2005](docs/rules/EFL2005.md) |
| EFL2006 | Correção | `Include` ignorado após projeção com `Select` | ✅ | [EFL2006](docs/rules/EFL2006.md) |
| EFL2007 | Correção | Comparação de strings não sargável em consulta EF | — | [EFL2007](docs/rules/EFL2007.md) |
| EFL2008 | Correção | `Update`/`Attach` redundante em entidade já rastreada | — | [EFL2008](docs/rules/EFL2008.md) |
| EFL2009 | Correção | Segunda operação em um `DbContext` antes de a primeira ser aguardada (`Task.WhenAll`, `Task.Run`) | — | [EFL2009](docs/rules/EFL2009.md) |
| EFL2010 | Correção | `.Result`, `.Wait()` ou `.GetAwaiter().GetResult()` em uma chamada assíncrona do EF | — | [EFL2010](docs/rules/EFL2010.md) |
| EFL3001 | Segurança | SQL bruto construído com interpolação ou concatenação de valores não constantes (injeção de SQL) | ✅ | [EFL3001](docs/rules/EFL3001.md) |
| EFL3002 | Segurança | SQL interpolado achatado em `string` antes de chegar a uma API de SQL bruto | — | [EFL3002](docs/rules/EFL3002.md) |
| EFL3003 | Segurança | `ExecuteDelete`/`ExecuteUpdate` em um `DbSet` inteiro, sem `Where` | — | [EFL3003](docs/rules/EFL3003.md) |

O EfLint resolve os tipos do EF Core por símbolo. Se o EF Core não estiver referenciado, os
analisadores não fazem nada.

## Configuração

Severidades usam as chaves padrão do Roslyn em `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.EFL3001.severity = error
```

Opções específicas do EfLint:

```ini
[*.cs]
eflint.EFL3001.enabled = false
eflint.EFL3002.enabled = true
# Os provedores aceitos são postgres, sqlserver e sqlite.
eflint.provider = postgres
# Use false para excluir First e FirstOrDefault com filtro.
eflint.EFL1005.includeFiltered = false
# Reporta também os casos cobertos por EF1002 ou EF1003.
eflint.EFL3001.reportBuiltInOverlap = true
```

## Relação com os analisadores do EF Core e as regras CA

O EF Core e o SDK do .NET já cobrem alguns dos mesmos problemas. O EfLint evita reportar a
mesma linha duas vezes quando consegue e documenta a sobreposição quando não consegue.

| EfLint | Equivalente embutido | O que o EfLint faz |
| --- | --- | --- |
| EFL3001 | [EF1002](https://learn.microsoft.com/ef/core/querying/sql-queries#passing-parameters) (EF Core 8+, string interpolada passada a um método de SQL bruto), EF1003 (EF Core 10+, concatenação) | O pacote detecta `Microsoft.EntityFrameworkCore.Analyzers` e sua versão no build. O EFL3001 deixa de reportar a string interpolada (EF Core 8+) e a concatenação (EF Core 10+) passadas diretamente ao método, e continua reportando `string.Format`, `string.Concat`, condicionais e valores usados como identificadores. Use `eflint.EFL3001.reportBuiltInOverlap = true` para reportar os dois. |
| EFL3002 | — | SQL interpolado achatado em uma variável `string` não é reportado por EF1002/EF1003. |
| EFL2002 | [CA2016](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2016) (repassar o parâmetro `CancellationToken`) | Os dois podem disparar na mesma chamada quando a CA2016 está habilitada. O EFL2002 é a variante específica do EF: também usa tokens de variáveis locais e de parâmetros de lambda, e só olha chamadas do EF Core. Habilite apenas um, por exemplo `dotnet_diagnostic.CA2016.severity = none`. |
| EFL1005 | `CoreEventId.FirstWithoutOrderByAndFilterWarning` (log em tempo de execução) | Por padrão, o EfLint reporta a falta de ordenação também em consultas com filtro. Use `eflint.EFL1005.includeFiltered = false` para seguir o aviso em tempo de execução para `First`/`FirstOrDefault`. O EF Core lança exceção para `Last` sem ordenação. |
| EFL1006 | `CoreEventId.RowLimitingOperationWithoutOrderByWarning` (log em tempo de execução) | O equivalente em tempo de compilação para `Skip`/`Take` sem ordenação. |
| EFL1010 | `RelationalEventId.MultipleCollectionIncludeWarning` (log em tempo de execução) | O equivalente em tempo de compilação; a correção adiciona `AsSplitQuery()`. |

## Desenvolvimento

A solução compila com o SDK .NET 8 fixado pelo `global.json`. Instale também o SDK .NET 10
para executar os testes do pacote com EF Core 10.

```shell
dotnet build EfLint.sln
dotnet test EfLint.sln
dotnet pack src/EfLint.Package/EfLint.Package.csproj -c Release
```

`samples/EfLint.Sample` viola intencionalmente todas as regras acima. Ele está fora da
configuração de build da solução para que `dotnet build -warnaserror` permaneça limpo; o teste
de integração compila o exemplo separadamente e valida o conjunto exato de diagnósticos.

## Licença

[MIT](LICENSE) — Hadagalberto Junior.
