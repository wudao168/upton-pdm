#requires -Version 7.5
[CmdletBinding(DefaultParameterSetName='Rollout')]
param(
    [Parameter(Mandatory)][string]$PayloadRoot,
    [Parameter(Mandatory,ParameterSetName='Rollout')][string[]]$Servers,
    [Parameter(Mandatory,ParameterSetName='Offer')][string]$OfferToAgentId,
    [Parameter(ParameterSetName='Offer')][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ReplaceOfferSha256,
    [Parameter(Mandatory)][version]$Version,
    [ValidateRange(5,720)][int]$TimeoutMinutes=35,
    [Parameter(ParameterSetName='Rollout')][switch]$MaintenanceWindow,
    [switch]$Activate
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/ClientUpdateSigning.ps1"
$root=(Resolve-Path "$PSScriptRoot/..").Path
$payload=(Resolve-Path -LiteralPath $PayloadRoot).Path
if (!$payload.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase) -or $Version.Revision -lt 0) { throw '请指定仓库内已验收的候选目录及四段版本。' }
$offerOnly=$PSCmdlet.ParameterSetName -eq 'Offer'
if ($offerOnly) {
    if ($OfferToAgentId -cnotmatch '^[a-f0-9]{32}$' -or [guid]::ParseExact($OfferToAgentId,'N') -eq [guid]::Empty) { throw '请核对转图代理的完整主机标识。' }
    $channelOrigin=(Get-Content -LiteralPath "$root/.local/api/wwwroot/client-bootstrap.json" -Raw | ConvertFrom-Json).ApiBaseUrl
    if (([uri]$channelOrigin).Scheme -notin 'http','https' -or ([uri]$channelOrigin).UserInfo -or ([uri]$channelOrigin).AbsolutePath -ne '/') { throw '请核对已部署的 PLM 服务地址。' }
    $Servers=@()
}
if (!$offerOnly -and (!$Servers.Count -or ($Servers.Count -eq 1 -and !$MaintenanceWindow))) { throw '单机更新需要明确指定维护窗口。' }
$manifest=Join-Path $payload 'upgrade/files.json'
$list=Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
$expected=@('Upton.Pdm.PreviewAgent.exe','Upton.Pdm.PreviewAgent.exe.config',
    'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe','preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe.config',
    'preview-worker\QRCoder.dll','preview-worker\SolidWorks.Interop.sldworks.dll','preview-worker\SolidWorks.Interop.swconst.dll','preview-worker\pdfium.dll')
if ($list.Version -cne $Version.ToString() -or $list.Files.Count -ne $expected.Count) { throw '清单版本或文件数量错误。' }
$inputFiles=[ordered]@{'files.json'=$manifest}
$pins=@{'files.json'=(Get-FileHash -LiteralPath $manifest).Hash}
foreach ($name in $expected) {
    $entry=@($list.Files | Where-Object Path -CEQ $name)
    $path=if ($name.Contains('\')) { Join-Path $payload $name } else { Join-Path $payload "agent/$name" }
    if ($entry.Count -ne 1 -or (Get-FileHash -LiteralPath $path).Hash -ne $entry[0].Sha256) { throw "清单文件不符 $name" }
    if ($name.EndsWith('.exe') -and (Get-Item -LiteralPath $path).VersionInfo.FileVersion -ne $Version.ToString()) { throw "程序版本不符 $name" }
    $key='payload/'+$name.Replace('\','/')
    $inputFiles[$key]=$path
    $pins[$key]=$entry[0].Sha256
}

function Read-PreviewHost([string]$Server) {
    $uri=[uri]$Server
    if (!$uri.IsAbsoluteUri -or $uri.Scheme -notin 'http','https' -or $uri.UserInfo -or $uri.Query -or $uri.Fragment) { throw '主机地址无效。' }
    $h=Invoke-RestMethod ($Server.TrimEnd('/')+'/health') -TimeoutSec 5 -MaximumRedirection 0 -NoProxy
    if ($h.status -ne 'ok' -or !$h.workerExists -or !$h.automaticUpdates -or !$h.accepting -or $h.updating -or
        $h.agentId -cnotmatch '^[0-9a-f]{32}$' -or $h.agentVersion -ne $h.workerVersion -or [version]$h.agentVersion -gt $Version) {
        throw "主机未就绪、身份或版本异常，已暂停发布 $Server"
    }
    $h
}

$mutex=[Threading.Mutex]::new($false,'Global\UPLM.PreviewAgent.Rollout')
$locked=$false
try {
    try { $locked=$mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (!$locked) { throw '已有转图代理发布在执行。' }
    $channel=Join-Path $root '.local/api/wwwroot/updates/preview-agent'
    $targets=[ordered]@{}
    $machines=@()
    if ($offerOnly) {
        $prior="$channel/$OfferToAgentId.json"
        if ($ReplaceOfferSha256) {
            if (!(Test-Path -LiteralPath $prior) -or (Get-FileHash -LiteralPath $prior).Hash -ne $ReplaceOfferSha256) { throw '原发布清单已变化，请重新核对。' }
            if ([version](Get-Content -LiteralPath $prior -Raw | ConvertFrom-Json).Version -ge $Version) { throw '替换版本必须高于原版本。' }
        } elseif (Test-Path -LiteralPath $prior) { throw '已有待处理清单，请核对原发布后再操作。' }
        $targets[$OfferToAgentId]=$null
    }
    foreach ($server in $Servers) {
        $h=Read-PreviewHost $server
        if (!$h.machine -or $h.machine -in $machines -or $targets.Contains($h.agentId)) { throw '主机或身份重复。' }
        $machines+=$h.machine
        if (Test-Path -LiteralPath "$channel/$($h.agentId).json") { throw '已有待处理清单，请先核对历史发布。' }
        $targets[$h.agentId]=$server
    }
    if (!$Activate) { Write-Output "预检通过，共 $($targets.Count) 台，未激活更新。"; return }
    $cert=Get-UplmUpdateSigningCertificate
    $stage=Join-Path $root ('tmp/preview-rollout-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stage)
    $package=Join-Path $stage 'update.zip'
    $zip=[IO.Compression.ZipFile]::Open($package,'Create')
    try {
        foreach ($item in $inputFiles.GetEnumerator()) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$item.Value,$item.Key)
        }
    } finally { $zip.Dispose() }
    $zip=[IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($entry in $zip.Entries) {
            $stream=$entry.Open()
            try { if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -ne $pins[$entry.FullName]) { throw '暂存期间候选变化。' } }
            finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    $hash=(Get-FileHash -LiteralPath $package).Hash.ToLowerInvariant()
    [void][IO.Directory]::CreateDirectory($channel)
    $dest="$channel/$hash.zip"
    if (!(Test-Path -LiteralPath $dest)) { [IO.File]::Copy($package,$dest) }
    if ((Get-FileHash -LiteralPath $dest).Hash -ne $hash) { throw '发布目录文件校验失败。' }
    foreach ($id in $targets.Keys) {
        if (!$offerOnly) {
            foreach ($other in $targets.Keys) {
                $health=Read-PreviewHost $targets[$other]
                if ($health.agentId -cne $other) { throw '主机身份发生变化。' }
                if ($other -eq $id) { $current=$health }
            }
            if ([version]$current.agentVersion -eq $Version) { continue }
        }
        $until=[datetime]::UtcNow.AddMinutes($TimeoutMinutes)
        $offer=[ordered]@{Version=$Version.ToString();Sha256=$hash;ExpiresUtcTicks=$until.Ticks
            Signature=Get-UplmUpdateSignature $cert "preview-agent-$id-$($until.Ticks)" $Version.ToString() $hash}
        $file="$channel/$id.json"
        $temp="$stage/$id.json"
        $offer|ConvertTo-Json|Set-Content -LiteralPath $temp -Encoding utf8NoBOM
        $pin=(Get-FileHash $temp).Hash
        if ($offerOnly) {
            # 仅发布主机专属清单。代理按本机版本、签名、空闲状态和更新设置自行决定是否安装。
            $activated = $false
            try {
                $base = ([uri]$channelOrigin).GetLeftPart([UriPartial]::Authority) + '/updates/preview-agent/'
                $download = Join-Path $stage 'download.zip'
                Invoke-WebRequest ($base + $hash + '.zip') -NoProxy -MaximumRedirection 0 -TimeoutSec 60 -OutFile $download
                if ((Get-FileHash -LiteralPath $download).Hash -ne $hash) { throw '在线更新包校验失败。' }
                $public = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
                try {
                    $signed = [Text.Encoding]::UTF8.GetBytes("UPLM-UPDATE-V1`npreview-agent-$id-$($until.Ticks)`n$($Version.ToString())`n$($hash.ToUpperInvariant())")
                    if (!$public.VerifyData($signed,[Convert]::FromBase64String($offer.Signature),'SHA256',[Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
                        throw '主机清单签名核验失败。'
                    }
                } finally { $public.Dispose() }
                if ((Get-FileHash -LiteralPath $temp).Hash -ne $pin -or (Get-FileHash -LiteralPath $dest).Hash -ne $hash) { throw '待发布文件发生变化。' }
                [IO.File]::Copy($temp, "$stage/$id.published.json")
                if ($ReplaceOfferSha256) {
                    if ((Get-FileHash -LiteralPath $file).Hash -ne $ReplaceOfferSha256) { throw '发布期间原清单已变化。' }
                    [IO.File]::Replace($temp,$file,"$stage/$id.previous.json")
                } else { [IO.File]::Move($temp,$file) }
                $activated = $true
                $liveFile = "$stage/$id.online.json"
                Invoke-WebRequest ($base + $id + '.json') -NoProxy -MaximumRedirection 0 -TimeoutSec 20 -OutFile $liveFile
                if ((Get-FileHash -LiteralPath $liveFile).Hash -ne $pin) { throw '在线清单校验失败。' }
                [pscustomobject]@{AgentId=$id; Version=$Version.ToString(); Sha256=$hash; ExpiresUtc=$until.ToString('o')
                    Offer=$file; Stage=$stage; Published=$true; InstalledConfirmed=$false}
            } catch {
                if ($activated -and [IO.File]::Exists($file) -and (Get-FileHash -LiteralPath $file).Hash -eq $pin) {
                    if ($ReplaceOfferSha256) {
                        [IO.File]::Replace("$stage/$id.previous.json",$file,"$stage/$id.withdrawn.json")
                    } else { [IO.File]::Move($file,"$stage/$id.withdrawn.json") }
                }
                throw
            }
            continue
        }
        [IO.File]::Move($temp,$file)
        try {
            $ready=0
            while ([datetime]::UtcNow -lt $until) {
                Start-Sleep -Seconds 10
                try { $check=Read-PreviewHost $targets[$id] } catch { $ready=0; continue }
                if ($check.agentId -cne $id) { throw '更新后主机身份不一致。' }
                if ([version]$check.agentVersion -eq $Version) { $ready++ } else { $ready=0 }
                if ($ready -ge 2) { break }
            }
            if ($ready -lt 2) { throw "未确认主机完成升级，停止后续发布 $($targets[$id])" }
            Write-Output "$($targets[$id]) 已升级到 $Version"
        } finally {
            if ((Get-FileHash -LiteralPath $file).Hash -ne $pin) { throw '更新清单已被其他操作改变，暂停发布。' }
            [IO.File]::Move($file,"$stage/$id.closed.json")
        }
    }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
