[CmdletBinding()]
param([Parameter(Mandatory)][string]$ExpectedTag)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN) -or [string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY)) {
    throw 'Reading a published release requires the workflow repository and token.'
}

$request = @{
    Uri = "https://api.github.com/repos/$env:GITHUB_REPOSITORY/releases/tags/$([Uri]::EscapeDataString($ExpectedTag))"
    Method = 'Get'
    Headers = @{
        Accept = 'application/vnd.github+json'
        'X-GitHub-Api-Version' = '2026-03-10'
        Authorization = "Bearer $env:GH_TOKEN"
    }
    MaximumRedirection = 0
    ConnectionTimeoutSeconds = 15
    OperationTimeoutSeconds = 30
    MaximumRetryCount = 0
    SkipHttpErrorCheck = $true
}

for ($attempt = 1; $attempt -le 3; $attempt++) {
    try {
        $response = Invoke-WebRequest @request
        $status = [int]$response.StatusCode
    }
    catch [System.Net.Http.HttpRequestException], [System.TimeoutException], [System.Threading.Tasks.TaskCanceledException] {
        $status = [int]$_.Exception.StatusCode
    }

    if ($status -eq 200) {
        return ($response.Content | ConvertFrom-Json)
    }
    if ($status -notin 0, 408, 429, 500, 502, 503, 504 -or $attempt -eq 3) {
        throw "Unable to read the published release after $attempt attempt(s) (status $status)."
    }
    Start-Sleep -Seconds (2 * $attempt)
}
