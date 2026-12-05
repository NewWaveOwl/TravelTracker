#requires -Version 7.0
# Run against the local AppHost started by aspire run. -Restart also verifies the data volume.
param([switch]$Restart)
$ErrorActionPreference = 'Stop'
$appHostProject = Join-Path $PSScriptRoot '../src/TravelTracker.AppHost/TravelTracker.AppHost.csproj'
$fixture = [guid]::NewGuid().ToString('N').Substring(0, 12)
$username = "aspire$fixture"
$password = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$tripName = "Aspire journey $fixture"

function Get-LocalOrigins {
    $description = aspire describe --apphost $appHostProject --format Json --non-interactive 2>$null | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Start the local AppHost with aspire run first.' }
    $origins = @{}
    foreach ($name in 'frontend', 'users', 'trips', 'attractions') {
        $resource = $description.resources | Where-Object displayName -eq $name
        $url = [uri]($resource.urls | Where-Object name -eq 'https').url
        if (!$url.IsLoopback -or $url.Scheme -ne 'https' -or $resource.healthStatus -ne 'Healthy') {
            throw "A healthy local HTTPS endpoint is required for $name."
        }
        $origins[$name] = $url.GetLeftPart('Authority')
    }
    return $origins
}

function Send-Checked($resource, $path, $method, $expected, $content, $token, $trace) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($method), ($origins[$resource] + $path))
    try {
        if ($content) { $request.Content = $content }
        if ($token) { $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token) }
        if ($trace) { $request.Headers.Add('traceparent', "00-$trace-1234567890abcdef-01") }
        $response = $client.Send($request)
        if ([int]$response.StatusCode -ne $expected) {
            $status = [int]$response.StatusCode
            $response.Dispose()
            throw "$resource $method expected HTTP $expected and received $status."
        }
        return $response
    } finally { $request.Dispose() }
}

function Send-Json($resource, $path, $body, $token, $expected) {
    $json = ConvertTo-Json -Depth 8 -InputObject $body -Compress
    $content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
    $response = Send-Checked $resource $path 'POST' $expected $content $token
    try { return $response.Content.ReadAsStringAsync().Result | ConvertFrom-Json }
    finally { $response.Dispose() }
}

function Submit-AuthForm($action) {
    $page = Send-Checked 'frontend' '/sign-in' 'GET' 200
    try {
        $html = $page.Content.ReadAsStringAsync().Result
        $match = [regex]::Match($html, 'name="__RequestVerificationToken"[^>]*value="([^"]+)"')
        if (!$match.Success) { throw 'Sign-in form omitted its antiforgery token.' }
        $fields = [Collections.Generic.Dictionary[string,string]]::new()
        $fields.Add('__RequestVerificationToken', [Net.WebUtility]::HtmlDecode($match.Groups[1].Value))
        $fields.Add('username', $username)
        $fields.Add('password', $password)
        if ($action -eq 'register') { $fields.Add('passwordConfirmation', $password) }
    } finally { $page.Dispose() }
    $content = [Net.Http.FormUrlEncodedContent]::new($fields)
    $result = Send-Checked 'frontend' "/auth/$action" 'POST' 302 $content
    try {
        $expected = if ($action -eq 'register') { '/sign-in?message=registration' } else { '/account' }
        if ($result.Headers.Location.OriginalString -ne $expected) { throw "Frontend $action did not redirect to $expected." }
    } finally { $result.Dispose() }
}

function Read-SavedTrip {
    $history = Send-Checked 'frontend' '/history' 'GET' 200
    try {
        if (!$history.Content.ReadAsStringAsync().Result.Contains($tripName)) { throw 'Saved trip missing from frontend History.' }
    } finally { $history.Dispose() }
    $detail = Send-Checked 'frontend' "/trips/$tripId" 'GET' 200 $null $null $traceId
    try {
        $html = $detail.Content.ReadAsStringAsync().Result
        if (!$html.Contains($tripName) -or !$html.Contains($placeName)) { throw 'Frontend itinerary omitted the saved trip or attraction.' }
    } finally { $detail.Dispose() }
}

function Confirm-ItineraryTrace {
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        $spans = aspire otel spans --trace-id $traceId --apphost $appHostProject --format Json --non-interactive 2>$null | ConvertFrom-Json
        $sources = @($spans | Where-Object kind -eq 'Server' | ForEach-Object { ($_.source -split '-', 2)[0] })
        if ('frontend' -in $sources -and 'trips' -in $sources -and 'users' -in $sources) {
            Write-Output 'Dashboard trace contains frontend, Trips and Users server spans for the same itinerary request.'
            return
        }
        Start-Sleep -Seconds 1
    }
    throw 'The dashboard did not record the expected frontend, Trips and Users trace.'
}

$origins = Get-LocalOrigins
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
try {
    (Send-Checked 'trips' '/api/v1/trips' 'GET' 401).Dispose()
    Submit-AuthForm 'register'
    Submit-AuthForm 'login'
    $token = (Send-Json 'users' '/api/v1/auth/login' @{ username = $username; password = $password } $null 200).accessToken
    $placeName = "Aspire attraction $fixture"
    $place = Send-Json 'attractions' '/api/v1/attractions' @{
        name = $placeName; lat = 45.5; lon = -73.5; estimatedVisitMinutes = 30
    } $token 201
    $start = [DateTimeOffset]::UtcNow.Date.AddDays(1).ToString('yyyy-MM-dd')
    $trip = Send-Json 'trips' '/api/v1/trips' @{
        name = $tripName; timeZone = 'UTC'; start = "${start}T08:00:00Z"; end = "${start}T12:00:00Z"
        isRoundTrip = $false; legs = @(); stops = @(@{ type = 'attraction'; placeId = $place.attractionId })
    } $token 201
    $tripId = [guid]$trip.tripId
    $traceId = [guid]::NewGuid().ToString('N')
    Read-SavedTrip
    Write-Output 'Anonymous Trips denial, frontend registration, catalogue-backed trip creation, History and itinerary passed.'

    Confirm-ItineraryTrace

    if ($Restart) {
        $null = aspire stop --apphost $appHostProject --non-interactive
        if ($LASTEXITCODE -ne 0) { throw 'Local AppHost stop failed.' }
        $null = aspire run --detach --apphost $appHostProject --non-interactive 2>$null
        if ($LASTEXITCODE -ne 0) { throw 'Local AppHost restart failed.' }
        $null = aspire wait frontend --status healthy --timeout 240 --apphost $appHostProject --non-interactive
        if ($LASTEXITCODE -ne 0) { throw 'Frontend did not regain readiness.' }
        $origins = Get-LocalOrigins
        Submit-AuthForm 'login'
        $traceId = [guid]::NewGuid().ToString('N')
        Read-SavedTrip
        Confirm-ItineraryTrace
        Write-Output 'Full AppHost restart, fresh frontend login and persisted itinerary passed.'
    }
} finally { $client.Dispose() }
