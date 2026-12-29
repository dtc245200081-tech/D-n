<#
.SYNOPSIS
    Stage 6 End-to-End, Concurrency & Fault-Tolerance Verification Script (Gate G6).
    Run after starting the Docker Compose stack:
        Copy-Item .env.example .env
        docker compose up --build -d
        .\scripts\verify-stage6.ps1
#>

[CmdletBinding()]
param(
    [string]$RegistrationApiUrl = "http://localhost:8080",
    [string]$CapacityHealthUrl = "http://localhost:8083",
    [string]$NotificationUrl = "http://localhost:8082",
    [string]$AuditHealthUrl = "http://localhost:8084",
    [string]$StudentWebUrl = "http://localhost:8085",
    [int]$ConcurrentRequests = 25
)

$ErrorActionPreference = "Stop"

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw "ASSERTION FAILED: $Message"
    }
}

Write-Host "=== 1. Checking Health Endpoints ===" -ForegroundColor Cyan
$healthTargets = @(
    "$RegistrationApiUrl/health/ready",
    "$CapacityHealthUrl/health/ready",
    "$NotificationUrl/health/ready",
    "$AuditHealthUrl/health/ready",
    "$StudentWebUrl/health/live"
)
foreach ($url in $healthTargets) {
    $resp = Invoke-WebRequest -UseBasicParsing -Uri $url -TimeoutSec 5
    Assert-True ($resp.StatusCode -eq 200) "Health endpoint $url returned $($resp.StatusCode)"
    Write-Host "  OK: $url" -ForegroundColor Green
}

Write-Host "=== 2. Checking Student.Web /config.json ===" -ForegroundColor Cyan
$cfg = Invoke-RestMethod -Uri "$StudentWebUrl/config.json" -TimeoutSec 5
Assert-True (-not [string]::IsNullOrWhiteSpace($cfg.registrationApiUrl)) "registrationApiUrl missing"
Assert-True (-not [string]::IsNullOrWhiteSpace($cfg.signalRHubUrl)) "signalRHubUrl missing"
Write-Host "  Config: registrationApiUrl=$($cfg.registrationApiUrl), signalRHubUrl=$($cfg.signalRHubUrl)" -ForegroundColor Green

Write-Host "=== 3. Checking Seed Courses ===" -ForegroundColor Cyan
$coursesResp = Invoke-RestMethod -Uri "$RegistrationApiUrl/api/courses?page=1&pageSize=20" -TimeoutSec 5
$it403 = $coursesResp.items | Where-Object { $_.courseCode -eq "IT403" } | Select-Object -First 1
Assert-True ($null -ne $it403) "Seed course IT403 not found"
Write-Host "  IT403 remainingSeats=$($it403.remainingSeats), capacityVersion=$($it403.capacityVersion)" -ForegroundColor Green

if ($it403.remainingSeats -eq 1) {
    Write-Host "=== 4. Running Last-Seat Concurrency Test on IT403 ($ConcurrentRequests parallel requests) ===" -ForegroundColor Cyan
    $courseId = $it403.id
    $jobs = 1..$ConcurrentRequests | ForEach-Object {
        $idx = $_
        Start-Job -ScriptBlock {
            param($apiUrl, $cId, $i)
            $studentId = switch ($i % 3) {
                0 { "11111111-1111-4111-8111-111111111111" }
                1 { "11111111-1111-4111-8111-111111111112" }
                default { "11111111-1111-4111-8111-111111111113" }
            }
            $body = @{ studentId = $studentId; courseId = $cId } | ConvertTo-Json
            $headers = @{
                "Idempotency-Key" = [guid]::NewGuid().ToString("D")
                "X-Correlation-ID" = "stage6-race-$i"
            }
            try {
                $r = Invoke-WebRequest -UseBasicParsing -Uri "$apiUrl/api/registrations" -Method Post -ContentType "application/json" -Headers $headers -Body $body -TimeoutSec 10
                [pscustomobject]@{ Status = [int]$r.StatusCode; Body = $r.Content }
            }
            catch {
                $statusCode = 0
                $errBody = ""
                if ($_.Exception.Response) {
                    $statusCode = [int]$_.Exception.Response.StatusCode
                    $reader = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
                    $errBody = $reader.ReadToEnd()
                }
                [pscustomobject]@{ Status = $statusCode; Body = $errBody }
            }
        } -ArgumentList $RegistrationApiUrl, $courseId, $idx
    }

    $results = $jobs | Wait-Job | Receive-Job
    $jobs | Remove-Job

    $createdCount = ($results | Where-Object { $_.Status -eq 201 }).Count
    $conflictCount = ($results | Where-Object { $_.Status -eq 409 }).Count
    Write-Host "  Results: 201 Created = $createdCount, 409 Conflict = $conflictCount" -ForegroundColor Green
    Assert-True ($createdCount -eq 1) "Expected exactly 1 winner (201), got $createdCount"
    Assert-True ($conflictCount -eq ($ConcurrentRequests - 1)) "Expected $($ConcurrentRequests - 1) conflicts (409), got $conflictCount"

    $updatedIt403 = Invoke-RestMethod -Uri "$RegistrationApiUrl/api/courses/$courseId" -TimeoutSec 5
    Assert-True ($updatedIt403.remainingSeats -eq 0) "Expected remainingSeats=0, got $($updatedIt403.remainingSeats)"
    Assert-True ($updatedIt403.registeredCount -le $updatedIt403.capacity) "Oversell detected!"
    Write-Host "  Verified IT403: registeredCount=$($updatedIt403.registeredCount)/$($updatedIt403.capacity), remainingSeats=0" -ForegroundColor Green
}
else {
    Write-Host "=== 4. Skipping Last-Seat Race (IT403 remainingSeats is $($it403.remainingSeats), expected 1 on fresh DB) ===" -ForegroundColor Yellow
}

Write-Host "=== 5. Fault Tolerance Check: Stop & Restart course-capacity-service ===" -ForegroundColor Cyan
docker compose stop course-capacity-service | Out-Null
try {
    $failBody = @{
        studentId = "11111111-1111-4111-8111-111111111111"
        courseId  = "22222222-2222-4222-8222-222222222221"
    } | ConvertTo-Json
    $failHeaders = @{
        "Idempotency-Key" = [guid]::NewGuid().ToString("D")
        "X-Correlation-ID" = "stage6-outage-cap"
    }
    $got503 = $false
    try {
        Invoke-WebRequest -UseBasicParsing -Uri "$RegistrationApiUrl/api/registrations" -Method Post -ContentType "application/json" -Headers $failHeaders -Body $failBody -TimeoutSec 10 | Out-Null
    }
    catch {
        $code = [int]$_.Exception.Response.StatusCode
        $got503 = ($code -eq 503 -or $code -eq 504)
        Write-Host "  Received expected outage status: $code" -ForegroundColor Green
    }
    Assert-True $got503 "Expected 503/504 while course-capacity-service was stopped"
}
finally {
    docker compose start course-capacity-service | Out-Null
    Start-Sleep -Seconds 6
}

Write-Host "=== 6. Checking PostgreSQL Audit Logs & Outbox Delivery ===" -ForegroundColor Cyan
$outboxPending = docker compose exec -T postgres psql -U postgres -d registration_db -t -A -c "SELECT COUNT(*) FROM outbox_messages WHERE published_at IS NULL;"
$auditCount = docker compose exec -T postgres psql -U postgres -d audit_db -t -A -c "SELECT COUNT(*) FROM audit_logs;"
Write-Host "  outbox_messages pending = $outboxPending, audit_logs total = $auditCount" -ForegroundColor Green

Write-Host "=== Stage 6 Verification Completed ===" -ForegroundColor Cyan
