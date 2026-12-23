# Codex handoff for Dockhand Automation

Use this file as the operating guide for Docker workloads on **Automation**, Dockhand environment **8**. The existing Dockhand endpoint is `http://ci.net.garyjs.com:3000`. A read-only check from the original Codex instance returned eight containers on Automation. Check access again from your own runtime.

## One-time setup

1. Give the Codex runtime private network access and DNS resolution for the Dockhand endpoint. The existing URL uses HTTP. Use it only over a trusted private network or tunnel, or set the URL to an HTTPS endpoint if one is available.
2. For Automation-only access, create a dedicated Dockhand user with an Enterprise RBAC role restricted to **Automation**. Start with container view and log access. Add lifecycle or stack deployment permissions only if the operator needs them. Generate an expiring token from that user's **Profile → API tokens**. Inject the token as `DOCKHAND_TOKEN` into the shell Codex runs in. Keep the token out of this document, the repository, chat, and shell command history. [API authentication](https://dockhand.pro/manual/#authentication) · [Enterprise RBAC](https://dockhand.pro/manual/#enterprise-rbac)
3. If environment-scoped RBAC is unavailable, an Automation-only setup needs a separate boundary, such as a C# gateway that holds the upstream credential and allows only approved operations against environment 8. The query parameter in this guide selects Automation. Anyone holding a broader credential can change it.
4. Set the URL in the Codex shell environment. The assignment below applies to the current PowerShell session. If Codex launches a fresh shell for each command, configure the variables in its parent runtime or inject them for each execution.

```powershell
$env:DOCKHAND_URL = 'http://ci.net.garyjs.com:3000'
```

## PowerShell helper

Load this block in the same shell as the examples below. It works without the Dockhand plugin. It leaves redirects disabled and adds the Automation environment to every request.

```powershell
function Invoke-AutomationDockhand {
    param(
        [Parameter(Mandatory)]
        [string]$Path,
        [ValidateSet('GET', 'POST')]
        [string]$Method = 'GET',
        [hashtable]$Body
    )

    if (-not $env:DOCKHAND_URL -or -not $env:DOCKHAND_TOKEN) {
        throw 'Set DOCKHAND_URL and inject DOCKHAND_TOKEN before calling Dockhand.'
    }
    if ($Path -notmatch '^/api/[^?]+$') {
        throw 'Supply an API path without a query string.'
    }

    $request = @{
        Uri = "$($env:DOCKHAND_URL.TrimEnd('/'))${Path}?env=8"
        Method = $Method
        Headers = @{ Authorization = "Bearer $env:DOCKHAND_TOKEN" }
        MaximumRedirection = 0
        TimeoutSec = 30
        ErrorAction = 'Stop'
    }
    if ($null -ne $Body) {
        $request.ContentType = 'application/json'
        $request.Body = $Body | ConvertTo-Json -Depth 8 -Compress
    }

    Invoke-RestMethod @request
}
```

## Verify access and inspect a workload

```powershell
$result = Invoke-AutomationDockhand -Path '/api/containers'
$containers = if ($null -ne $result.containers) { $result.containers } else { $result }
$containers | Select-Object id, name, image, state, status

# Use the full ID from the list.
$id = [uri]::EscapeDataString('<container-id>')
$details = Invoke-AutomationDockhand -Path "/api/containers/$id/inspect"
$details.State | Select-Object Status, Running, StartedAt, ExitCode
Invoke-AutomationDockhand -Path "/api/containers/$id/logs"
```

With an Automation-only credential, check the boundary once from the new runtime. Make a read-only `GET /api/containers?env=2` against the same Dockhand URL with the same bearer header. It should deny access to **Containers External**. A successful response, including an empty list, does not establish the boundary. Treat a network error as inconclusive. Avoid dumping full inspect responses or unreviewed logs into chat because they can contain secrets.

## Requested changes

Resolve the exact container or stack on Automation before acting. Preserve stack configuration, environment overrides, and volumes. Run only the operation the user requested.

| Operation | API path passed to the helper | Body |
| --- | --- | --- |
| Restart container | `/api/containers/<id>/restart` | None |
| Stop container | `/api/containers/<id>/stop` | None |
| Update one container image | `/api/containers/batch-update` | `@{ containerIds = @('<full-id>') }` |
| Redeploy a Compose stack | `/api/stacks/<encoded-name>/deploy` | Pass only the deploy options appropriate to the stack, such as `@{ pull = $true }` for an image-backed stack |
| Deploy a registered Git stack | `/api/git/stacks/<stack-id>/deploy` | Follow the running Dockhand version's API contract |

Use `-Method POST` for these operations. List Compose stacks with `GET /api/stacks` and registered Git stacks with `GET /api/git/stacks`. For Git stacks, explicitly verify that the selected stack belongs to environment 8 before deploying. Confirm the desired Git revision and check the deployed revision separately from the running image. [Dockhand API reference](https://dockhand.pro/manual/#api-reference)

After a change, list or inspect again, confirm the expected state, and check the running image or new container ID for updates. For services with a readiness endpoint, wait for readiness and run a live check. If a request times out, inspect the current state before retrying. On failure, report the operation, HTTP status, and relevant sanitized logs.

Use Dockhand for container operations. SSH is a separate setup for OS-level work and requires its own authorization and credentials.
