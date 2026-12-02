# Installing Excp.Crm packages in a .NET 10 API

Two packages are published to GitHub Packages, the NuGet feed of the `amrelmenbawy` account:

| Package | Contains | Install |
|---|---|---|
| `Excp.Crm.WebApi` | The Web API implementation and `AddExcpCrm(...)` | Install this one |
| `Excp.Crm.Sdk` | `IOrganizationService`, `Entity`, `QueryExpression`, messages, metadata types | Comes automatically with `Excp.Crm.WebApi` |

Feed URL: `https://nuget.pkg.github.com/amrelmenbawy/index.json`

GitHub Packages always needs a token to download, even for public packages, and it only accepts a
**personal access token (classic)**.

## 1. Publish a version (maintainers)

1. Merge the changes to `main` and add a section to `CHANGELOG.md`.
2. Tag the merge commit and push the tag:

   ```bash
   git tag v0.1.0-preview.1
   git push origin v0.1.0-preview.1
   ```

3. The **Publish packages** workflow tests, packs and pushes both packages with that version. It uses
   the workflow's own `GITHUB_TOKEN`, so no secret has to be created. Tags that are not
   `v<major>.<minor>.<patch>[-prerelease]` or not on `main` are rejected.

A version can be published only once. To fix a released version, publish the next one.

**Visibility:** a package linked to a repository inherits that repository's visibility by default.
`CRM.Core.SDK` is public, so the packages will be public too (still token-only to download). To make
them private, make the repository private, or change the package's visibility in its GitHub settings
after the first publish.

## 2. Create a token for installing (each developer and each build server)

GitHub → Settings → Developer settings → Personal access tokens → **Tokens (classic)** → Generate new
token, with only the **`read:packages`** scope and an expiry date. Treat it like a password.

## 3. Add `nuget.config` to the API repository

Commit this file at the root of the API repository. It contains no secret: the user name and token are
read from environment variables.

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="ExcpGitHub" value="https://nuget.pkg.github.com/amrelmenbawy/index.json" />
  </packageSources>

  <!-- Excp.Crm.* only from our feed; everything else only from nuget.org. -->
  <packageSourceMapping>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
    <packageSource key="ExcpGitHub">
      <package pattern="Excp.Crm.*" />
    </packageSource>
  </packageSourceMapping>

  <packageSourceCredentials>
    <ExcpGitHub>
      <add key="Username" value="%EXCP_NUGET_USER%" />
      <add key="ClearTextPassword" value="%EXCP_NUGET_TOKEN%" />
    </ExcpGitHub>
  </packageSourceCredentials>
</configuration>
```

The package source mapping stops anyone from slipping a same-named `Excp.Crm.*` package in through
nuget.org.

## 4. Set the variables

**Developer machine (Windows, PowerShell), once:**

```powershell
[Environment]::SetEnvironmentVariable("EXCP_NUGET_USER", "your-github-user", "User")
[Environment]::SetEnvironmentVariable("EXCP_NUGET_TOKEN", "ghp_...", "User")
```

Restart Visual Studio afterwards so it picks them up.

**GitHub Actions (API repository):** store the token as a repository secret `EXCP_NUGET_TOKEN`, then:

```yaml
- run: dotnet restore
  env:
    EXCP_NUGET_USER: your-github-user
    EXCP_NUGET_TOKEN: ${{ secrets.EXCP_NUGET_TOKEN }}
```

**Azure DevOps:** add `EXCP_NUGET_TOKEN` as a secret pipeline variable and map it into the restore step:

```yaml
- script: dotnet restore
  env:
    EXCP_NUGET_USER: your-github-user
    EXCP_NUGET_TOKEN: $(EXCP_NUGET_TOKEN)
```

Secret variables are not passed to scripts unless mapped like this.

If the API is built on Azure App Service itself (deployment from source), add the two variables as
App Service application settings. If it is built in a pipeline and deployed as compiled output, the
App Service does not need them.

## 5. Install

```bash
dotnet add package Excp.Crm.WebApi --version 0.1.0-preview.1
```

## 6. Move the API code from Microsoft.Xrm.Sdk

1. Target `net10.0` (an ASP.NET Core project). Remove `Microsoft.CrmSdk.CoreAssemblies`,
   `Microsoft.CrmSdk.XrmTooling.CoreAssembly` and any `Microsoft.Xrm.Sdk.dll` references.
2. Replace namespaces:

   | Before | After |
   |---|---|
   | `Microsoft.Xrm.Sdk` | `Excp.Crm.Sdk` |
   | `Microsoft.Xrm.Sdk.Query` | `Excp.Crm.Sdk.Query` |
   | `Microsoft.Xrm.Sdk.Messages`, `Microsoft.Crm.Sdk.Messages` | `Excp.Crm.Sdk.Messages` |
   | `Microsoft.Xrm.Sdk.Metadata` | `Excp.Crm.Sdk.Metadata` |

3. Register once in `Program.cs`:

   ```csharp
   builder.Services.AddExcpCrm(builder.Configuration);
   ```

4. Configure the org in `appsettings.json` (no secrets):

   ```json
   "Crm": {
     "Url": "https://crm.example.com/OrgName",
     "ApiVersion": "9.0",
     "UseWindowsAuthentication": true,
     "ServiceAccount": { "Domain": "CORP", "UserName": "svc-crm" }
   }
   ```

   The password goes in an environment variable or secret store as `Crm__ServiceAccount__Password`.

5. Replace `new OrganizationServiceProxy(...)` / `new CrmServiceClient(...)` and static service
   helpers with constructor injection of `IOrganizationService` (or `ICrmServiceFactory`).
6. Errors arrive as `HttpRequestException` carrying CRM's error message, not
   `FaultException<OrganizationServiceFault>`; update `catch` blocks.
7. Check the API against the known differences and unsupported features in
   [Excp-Crm-Layer.md](Excp-Crm-Layer.md). Unsupported calls throw `NotSupportedException`, so a
   test run shows them.

### Hosting on Azure (check before go-live)

The CRM Web API is reached over the network with Windows (NTLM/Negotiate) authentication. From Azure:

- The API must be able to reach the CRM server (for example, VNet integration with a VPN or
  ExpressRoute to the network where CRM runs, or a Hybrid Connection).
- The App Service process identity is not a domain account, so configure an explicit
  `Crm:ServiceAccount` with the password in App Service settings or Key Vault.

Neither of these has been tested against your environment yet.

## Updating

Bump the version in the API's `.csproj`, or run `dotnet add package Excp.Crm.WebApi --version <new>`,
and read the CHANGELOG entry for breaking changes first. Until 1.0.0, minor versions may break.
