$cert = New-SelfSignedCertificate -Subject "CN=EwsGraphProxy-Dev" `
    -CertStoreLocation "Cert:\CurrentUser\My" `
    -KeyExportPolicy Exportable -KeySpec Signature `
    -KeyLength 2048 -KeyAlgorithm RSA -HashAlgorithm SHA256
$cert.Thumbprint    # put this value into appsettings / user secrets

# .cer to upload to the Entra app registration:
Export-Certificate -Cert $cert -FilePath EwsGraphProxy-Dev.cer


cd src/EwsGraphProxy.Host
dotnet user-secrets set "Proxy:Graph:TenantId" "<TENANT-ID>"
dotnet user-secrets set "Proxy:Graph:ClientId" "<CLIENT-ID>"
dotnet user-secrets set "Proxy:Graph:ClientCertificateThumbprint" $cert.Thumbprint