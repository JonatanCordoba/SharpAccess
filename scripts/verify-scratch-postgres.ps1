#Requires -Version 7.0
[CmdletBinding()]
param([string]$ConnectionString = $env:SHARPACCESS_POSTGRES_TEST_CONNECTION_STRING)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Require an independently provisioned cluster ID before any provider can reset the private G1 database.
# Accept a single unambiguous loopback DSN. Do not put credentials in command arguments or diagnostics.
if ($env:SHARPACCESS_PROVIDER_TEST_ALLOW_RESET -cne 'true' -or
    $env:SHARPACCESS_TEST_CLUSTER_ID -cnotmatch '^\d{15,20}$' -or $env:PGHOSTADDR -or $env:PGSERVICE -or
    $ConnectionString -cnotmatch '\AHost=127\.0\.0\.1;Port=([1-9]\d{3,4});Database=sharpaccess_contract_tests_g1;Username=g1_runner;Password=([a-f0-9]{64});Pooling=false;Timeout=15;Command Timeout=30;Cancellation Timeout=2000\z') {
    throw 'A private G1 cluster, explicit reset permission and a loopback scratch connection are required.'
}
$port = [int]$Matches[1]
if ($port -lt 1024 -or $port -gt 65535) { throw 'Invalid scratch port.' }
$previous = $env:PGPASSWORD
try {
    $env:PGPASSWORD = $Matches[2]
    $query = 'SELECT system_identifier, current_database(), current_user, inet_server_addr(), inet_server_port() FROM pg_control_system()'
    $identity = @(& psql -X -w -A -t -h 127.0.0.1 -p $port -U g1_runner -d sharpaccess_contract_tests_g1 -c $query)
    if ($LASTEXITCODE -ne 0 -or $identity.Count -ne 1 -or $identity[0] -cne "$env:SHARPACCESS_TEST_CLUSTER_ID|sharpaccess_contract_tests_g1|g1_runner|127.0.0.1|$port") {
        throw 'Wrong PostgreSQL server identity.'
    }
}
finally { $env:PGPASSWORD = $previous }
