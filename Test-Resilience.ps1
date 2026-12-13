#requires -Version 7.4
param([switch]$PerconaOnly,[switch]$SearchOnly)
$ErrorActionPreference='Stop'
if (!$IsWindows -or ($PerconaOnly -and $SearchOnly)) { throw 'Use Windows and select at most one suite.' }
$project='e2e-validation-'+[guid]::NewGuid().ToString('N').Substring(0,12)
$compose=Join-Path $PSScriptRoot 'infra/database-tests/validation.yaml'
$tests=Join-Path $PSScriptRoot 'tests/E2ETester.IntegrationTests'
$output=Join-Path $PSScriptRoot ('artifacts/resilience-'+$(if ($PerconaOnly) { 'pxc' } else { 'suite' }))
$dir=[IO.Directory]::CreateTempSubdirectory('e2e-tls-')
$previous=@{}
foreach($name in 'E2E_VALIDATION_PASSWORD','E2E_CERT_DIR','E2E_VALIDATION_PORTS') {
    $previous[$name]=[Environment]::GetEnvironmentVariable($name)
}
function Invoke-ValidationCompose {
    & docker compose --progress quiet -p $project -f $compose @args
    if ($LASTEXITCODE) { throw 'Disposable validation environment failed.' }
}
function New-ValidationCertificate {
    $from=[DateTimeOffset]::UtcNow.AddMinutes(-5)
    $caKey=[Security.Cryptography.RSA]::Create(2048)
    $key=[Security.Cryptography.RSA]::Create(2048)
    $caRequest=[Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Disposable Validation CA',$caKey,'SHA256',[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true,$false,0,$true))
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension]::new($caRequest.PublicKey,$false))
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new('KeyCertSign,CrlSign',$true))
    $ca=$caRequest.CreateSelfSigned($from,$from.AddDays(1))
    $request=[Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost',$key,'SHA256',[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $san=[Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName('localhost')
    $request.CertificateExtensions.Add($san.Build())
    if ($listener) {
        $url="http://127.0.0.1:$($listener.LocalEndpoint.Port)/$project.crl"
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.CertificateRevocationListBuilder]::BuildCrlDistributionPointExtension([string[]]@($url)))
        $crl=[Security.Cryptography.X509Certificates.CertificateRevocationListBuilder]::new().Build($ca,1,$from.AddHours(4),'SHA256',[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        [IO.File]::WriteAllBytes("$dir/ca.crl",$crl)
    }
    $cert=$request.Create($ca,$from,$from.AddHours(3),[guid]::NewGuid().ToByteArray())
    [IO.File]::WriteAllText("$dir/ca.pem",$ca.ExportCertificatePem())
    [IO.File]::WriteAllText("$dir/server.pem",$cert.ExportCertificatePem())
    [IO.File]::WriteAllText("$dir/key.pem",$key.ExportPkcs8PrivateKeyPem())
    $cert.Dispose()
    $ca.Dispose()
    $key.Dispose()
    $caKey.Dispose()
}
function Invoke-ValidationSuite([string[]]$nodes,[int]$port,[string]$mode) {
    try {
        try { Invoke-ValidationCompose up -d --wait --wait-timeout 360 @nodes }
        catch {
            Invoke-ValidationCompose logs --tail 200 | Select-String 'ERROR|FATAL|WSREP_SST:.*[Ee]rror' |
                ForEach-Object { $_.Line.Replace($env:E2E_VALIDATION_PASSWORD,'***') } | Select-Object -First 8
            throw
        }
        $env:E2E_VALIDATION_PORTS=($nodes | ForEach-Object {
            $endpoint=Invoke-ValidationCompose port $_ $port
            if ($endpoint -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Expected a loopback port.' }
            $Matches[1]
        }) -join ','
        & dotnet run --project $tests --configuration Release --artifacts-path $output --no-build -- $mode
        if ($LASTEXITCODE) { throw "Validation failed for $mode" }
    }
    finally { Invoke-ValidationCompose down --volumes --remove-orphans }
}
try {
    $env:E2E_VALIDATION_PASSWORD='Aa9!'+[guid]::NewGuid().ToString('N')
    $env:E2E_CERT_DIR=$dir.FullName.Replace('\','/')
    & dotnet build $tests --configuration Release --artifacts-path $output -v:q
    if ($LASTEXITCODE) { throw 'Build failed.' }
    $listener=$null
    $job=$null
    if (!$SearchOnly) {
        New-ValidationCertificate
        Invoke-ValidationSuite @('first','second','third') 3306 '--pxc'
    }
    if (!$PerconaOnly) {
        $env:E2E_VALIDATION_PASSWORD='Aa9!'+[guid]::NewGuid().ToString('N')
        $listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
        $listener.Start()
        New-ValidationCertificate
        # Serve only the test CA's signed revocation list, never the temporary key directory.
        $job=Start-ThreadJob -ArgumentList $listener,"$dir/ca.crl" -ScriptBlock {
            param($socket,$path)
            $bytes=[IO.File]::ReadAllBytes($path)
            while ($true) {
                try { $client=$socket.AcceptTcpClient() } catch { break }
                try {
                    $stream=$client.GetStream()
                    $stream.ReadTimeout=2000
                    $reader=[IO.StreamReader]::new($stream)
                    while ($reader.ReadLine()) {}
                    $header=[Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Type: application/pkix-crl`r`nContent-Length: $($bytes.Length)`r`nConnection: close`r`n`r`n")
                    $stream.Write($header,0,$header.Length)
                    $stream.Write($bytes,0,$bytes.Length)
                } finally { $client.Dispose() }
            }
        }
        Invoke-ValidationSuite @('secure') 9200 '--secure-search'
    }
}
finally {
    if ($listener) { $listener.Stop() }
    if ($job) { Remove-Job -Job $job -Force }
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name,$previous[$name],'Process') }
    foreach ($file in 'ca.pem','server.pem','key.pem','ca.crl') {
        $path=Join-Path $dir.FullName $file
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    $dir.Delete()
}
