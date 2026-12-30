[CmdletBinding()]
param(
    [string]$ServerUrl,
    [guid]$CompanyId,
    [string]$OutputDirectory = [Environment]::GetFolderPath('DesktopDirectory'),
    [switch]$CreateA1,
    [PSCredential]$Credential,
    [switch]$AfterUpgrade
)

$ErrorActionPreference = 'Stop'
$projectCode = 'P702245'
$revision = 'E-P702245-0-B01'
$mother = '02010010361'
$projectMother = '03020006658'
$u9Version = 'A1'
$bomFields = @('itemCode', 'bomVersionCode', 'organizationCode', 'lot', 'productUomCode', 'status', 'effectiveDate', 'disableDate')
$expectedProjectId = '284d932e-a0f3-4c7b-91b8-c7282daaea77'

if ($AfterUpgrade -and (!$CreateA1 -or !$Credential -or $ServerUrl -ne 'http://127.0.0.1:5173')) {
    throw '随升级补建必须使用本机 PLM 地址和已授权的 PLM 登录凭据。'
}

if (!$ServerUrl) { $ServerUrl = Read-Host '正式 PLM 地址' }
[uri]$base = $null
if (![uri]::TryCreate($ServerUrl.Trim(), [UriKind]::Absolute, [ref]$base) -or
    ($base.Scheme -ne 'https' -and !($base.Scheme -eq 'http' -and $base.IsLoopback)) -or
    $base.UserInfo -or $base.Query -or $base.Fragment) {
    throw '请输入正式 PLM 的 HTTPS 地址，或在服务器上使用本机回环 HTTP 地址。'
}
if (!(Test-Path -LiteralPath $OutputDirectory -PathType Container)) { throw '报告目录不存在。' }
$baseUrl = $base.AbsoluteUri.TrimEnd('/')
$auth = @{}
if ($CompanyId -and $CompanyId -ne [guid]::Empty) { $auth['X-Company-Id'] = $CompanyId.ToString() }

function Invoke-Plm([string]$Path, [AllowNull()][hashtable]$Body = $null) {
    $request = @{ Uri = $baseUrl + $Path; Headers = $auth; TimeoutSec = 90; MaximumRedirection = 0 }
    if ($null -ne $Body) {
        $request.Method = 'Post'
        $request.ContentType = 'application/json; charset=utf-8'
        $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Compress -Depth 6))
    }
    try {
        # Windows PowerShell 5.1 can emit JSON arrays as one pipeline object.
        $response = Invoke-RestMethod @request
        foreach ($entry in $response) { $entry }
    }
    catch {
        $status = $_.Exception.Response.StatusCode
        if ($Path -like '*historical-create-preview' -and $status -eq 404) {
            throw '当前 PLM 服务还没有历史电气件补建接口。请核对正式服部署版本。'
        }
        if ($Path -like '*historical-create-execute') {
            $hint = if ($status) { "HTTP $([int]$status)。" } else { '' }
            throw "补建接口未确认结果。$($hint)请先查询 U9C A1 和 PLM 回执，再决定是否需要继续处理。"
        }
        if ($status) { throw "查询 $Path 失败，HTTP $([int]$status)。请核对 PLM 地址、账号和权限。" }
        throw "查询 $Path 失败。请核对服务器连通性和证书。"
    }
}

$ownsPassword = !$Credential
$username = if ($Credential) { $Credential.UserName } else { Read-Host '有项目查看和 U9C BOM 查询权限的 PLM 账号' }
$password = if ($Credential) { $Credential.Password } else { Read-Host 'PLM 登录密码' -AsSecureString }
try {
    $plain = [Net.NetworkCredential]::new('', $password).Password
    $session = Invoke-Plm '/api/auth/login' @{
        username = $username; password = $plain; clientType = 'web'
        clientInstanceId = [guid]::NewGuid().ToString('N')
    }
}
finally {
    $plain = $null
    if ($ownsPassword) { $password.Dispose() }
}
if (!$session.accessToken) { throw 'PLM 未建立会话，请在网页上检查登录或改密状态。' }
$auth['Authorization'] = 'Bearer ' + $session.accessToken
if ($session.activeCompanyId) { $auth['X-Company-Id'] = $session.activeCompanyId }
$session = $null

$projectId = [guid]$expectedProjectId
if (!$AfterUpgrade) {
    $project = @(Invoke-Plm '/api/projects' | Where-Object { [string]$_.code -eq $projectCode })
    if ($project.Count -ne 1) { throw "未唯一找到项目 $projectCode，请核对正式地址、公司和可见范围。" }
    if (![guid]::TryParse([string]$project[0].id, [ref]$projectId) -or $projectId -eq [guid]::Empty) {
        throw "项目 $projectCode 的标识无效，已停止核对。"
    }
}
$path = '/api/projects/' + $projectId.ToString('D')
$headers = @(Invoke-Plm "$path/bom-headers")
$binding = @($headers | Where-Object { $_.kind -eq 'Electrical' })
if ($binding.Count -ne 1 -or $binding[0].materialCode -ne $mother) {
    throw "当前项目的电气件母件与 $mother 不一致，已停止核对。"
}

$packages = @(Invoke-Plm "$path/release-packages" | Where-Object {
    $_.publishedAt -and $_.state -in @('Published', 5)
})
$versions = @(Invoke-Plm "$path/bom-versions?kind=Electrical&summary=true")
$versionIds = @($versions | Where-Object { $_.label -eq $revision } | ForEach-Object { $_.id })
$matched = @($packages | Where-Object {
    $_.scope -in @('ElectricalFormal', 4) -and (
        $_.electricalBomRevision -eq $revision -or
        ($_.electricalBomVersionId -and $_.electricalBomVersionId -in $versionIds)
    )
})
$report = [ordered]@{
    project = $projectCode
    projectId = $projectId
    expectedPlmVersion = $revision
    mother = $mother
    u9Version = $u9Version
    checkedAt = (Get-Date).ToString('o')
    configurationVersion = $null
    packageMatches = $matched.Count
    electricalReleases = @($packages | Where-Object {
        $_.scope -in @('ElectricalFormal', 'ElectricalSupplement', 'ElectricalLongLead', 'LegacyCombined', 4, 5, 9, 0) -or
        ($_.scope -in @('PlannedOutsidePurchase', 12) -and $_.electricalBomSnapshot.Count)
    } | Select-Object id, number, scope, publishedAt, electricalBomRevision, electricalBomVersionId)
    plmRelease = $null
    plmLines = @()
    u9Matches = 0
    u9ExactReturnedHeaders = $null
    u9Header = $null
    u9Lines = @()
    u9SourceCheck = $null
    history = $null
    blockers = $null
    missingCodes = @()
    sameCodes = @()
    messages = @()
}

try { $report.configurationVersion = (Invoke-Plm '/client-bootstrap.json').configurationVersion }
catch { $report.messages += $_.Exception.Message }

if ($matched.Count -eq 1) {
    $release = $matched[0]
    $report.plmRelease = $release | Select-Object id, number, scope, publishedAt, electricalBomRevision,
        electricalBomVersionId, wholeSetMultiplier, setSelection
    $report.plmLines = @($release.electricalBomSnapshot | Where-Object { $_ } | Select-Object id, sequence,
        drawingNumber, name, quantity, unit, isManuallyExcluded, isReleaseExcluded, isPendingRemoval, historicalOrigin)
    try { $report.blockers = @(Invoke-Plm "$path/u9-sync-blockers?releasePackageId=$($release.id)") }
    catch { $report.messages += $_.Exception.Message }
}
else { $report.messages += '未唯一匹配指定版本的正式发布包。请先核对发布包清单。' }

try {
    $report.history = @(Invoke-Plm "$path/u9-sync-history" | Where-Object {
        $_.kind -eq 'Electrical' -and $_.itemCode -eq $mother -and $_.version -eq $u9Version
    })
}
catch { $report.messages += $_.Exception.Message }
try {
    $query = Invoke-Plm '/api/u9-boms/query' @{ itemCode = $mother; bomVersionCode = $u9Version }
    if ($null -eq $query.result) { throw 'U9C BOM 接口未返回可核对的结果。' }
    $returned = @($query.result.boms | Where-Object { $_ })
    $report.u9ExactReturnedHeaders = @($returned | Select-Object -Property $bomFields)
    $matches = @($returned | Where-Object {
        ([string]$_.itemCode).Trim() -eq $mother -and ([string]$_.bomVersionCode).Trim() -eq $u9Version
    })
    $report.u9Matches = $matches.Count
    if ($matches.Count -eq 1) {
        $report.u9Header = $matches[0] | Select-Object -Property $bomFields
        $report.u9Lines = @($matches[0].components | Where-Object { $_ -and $_.isDelete -ne $true } |
            Select-Object sequence, itemCode, usageQty, issueUomCode, parentQty, isEffective, effectiveDate, disableDate)
        $u9Codes = @($report.u9Lines | ForEach-Object { ([string]$_.itemCode).Trim() } | Sort-Object -Unique)
        $plmCodes = @($report.plmLines | Where-Object {
            $_.drawingNumber -and !$_.isManuallyExcluded -and !$_.isReleaseExcluded -and !$_.isPendingRemoval
        } | ForEach-Object { $_.drawingNumber.Trim() } | Sort-Object -Unique)
        $report.missingCodes = @($plmCodes | Where-Object { $_ -notin $u9Codes })
        $report.sameCodes = @($plmCodes | Where-Object { $_ -in $u9Codes })
        $report.messages += '同号和缺号仅供核对。补写数量需结合提前下发、历史基线、批准范围和回执确认。'
    }
    else { $report.messages += 'U9C 未返回唯一的原 A1，本次无法计算可补数量。' }
}
catch { $report.messages += $_.Exception.Message }

if ($report.u9Matches -ne 1 -or $AfterUpgrade) {
    # 对空结果、多张 A1 或接口错误继续定位来源。空数组表示查询成功但无记录，null 表示未取得结果。
    $mainHeader = @($headers | Where-Object { $_.kind -eq 'Master' })
    $source = [ordered]@{
        configuration = $null
        electricalMaterial = $null
        electricalBomAllVersions = $null
        expectedProjectMother = $projectMother
        actualProjectMother = @($mainHeader | ForEach-Object { $_.materialCode })
        projectBomA1 = $null
    }
    $report.u9SourceCheck = $source
    try {
        $config = Invoke-Plm '/api/u9-material-integration'
        [uri]$erpAddress = $null
        $erpServer = if ([uri]::TryCreate([string]$config.baseUrl, [UriKind]::Absolute, [ref]$erpAddress) -and
            $erpAddress.Scheme -in @('http', 'https')) { "$($erpAddress.Scheme)://$($erpAddress.Authority)" }
        $source.configuration = [ordered]@{
            server = $erpServer
            enterpriseCode = $config.enterpriseCode
            organizationCode = $config.organizationCode
            bomQueryPath = $config.bomQueryPath
        }
    }
    catch { $report.messages += $_.Exception.Message }
}

if ($report.u9Matches -ne 1) {
    try {
        $item = Invoke-Plm "/api/u9-material-query/$mother"
        if ($null -eq $item -or $item.responseCode -ne 0) { throw 'U9C 未返回可核对的料品查询结果。' }
        $source.electricalMaterial = @($item.items | Where-Object { $_ } |
            Select-Object u9ItemCode, u9Specification, u9CategoryCode, u9UnitCode)
    }
    catch { $report.messages += $_.Exception.Message }
    try {
        $allVersions = Invoke-Plm '/api/u9-boms/query' @{ itemCode = $mother }
        if ($null -eq $allVersions.result) { throw 'U9C 未返回电气件母件的全部版本结果。' }
        $source.electricalBomAllVersions = @($allVersions.result.boms | Where-Object { $_ } |
            Select-Object -Property $bomFields)
    }
    catch { $report.messages += "电气件母件全部版本查询。$($_.Exception.Message)" }
    if ($mainHeader.Count -eq 1 -and $mainHeader[0].materialCode -eq $projectMother) {
        try {
            $parent = Invoke-Plm '/api/u9-boms/query' @{ itemCode = $projectMother; bomVersionCode = $u9Version }
            if ($null -eq $parent.result) { throw 'U9C 未返回项目主 BOM 的 A1 查询结果。' }
            $source.projectBomA1 = @($parent.result.boms | Where-Object { $_ } |
                Select-Object -Property ($bomFields + @{ Name = 'electricalChildSequences'; Expression = {
                    @($_.components | Where-Object { $_.itemCode -eq $mother -and $_.isDelete -ne $true } |
                        ForEach-Object { $_.sequence })
                }}))
        }
        catch { $report.messages += "项目主 BOM 查询。$($_.Exception.Message)" }
    }
    else { $report.messages += '正式 PLM 主 BOM 料号与核查预期不一致，已跳过该母件的查询。' }
}

$filename = $projectCode + '_电气件BOM补同步核查_' + (Get-Date -Format 'yyyy-MM-dd_HHmmssfff') + '.json'
$destination = Join-Path $OutputDirectory $filename
$report | ConvertTo-Json -Depth 24 | Set-Content -LiteralPath $destination -Encoding UTF8
Write-Host "核查结果已保存 $destination"
Write-Host "匹配发布包 $($report.packageMatches)，冻结明细 $($report.plmLines.Count) 行，U9C A1 匹配 $($report.u9Matches) 张。"

if (!$CreateA1) { return }

$expectedPackageId = '5397fdf9-c850-4bbc-9e10-56fe3034db8a'
$expectedPackageNumber = 'RP-P702245-0-20261230-0002'
$expectedErp = 'http://10.7.7.188'
$expectedEnterprise = '01'
$expectedOrganization = '7'
$expectedEffectiveDate = '2019-12-01'
$expectedQuantity = 86
$expectedLines = 47
$expectedSequence = 30
if ($projectId.ToString('D') -ne $expectedProjectId -or $report.plmRelease.id -ne $expectedPackageId -or
    $report.plmRelease.number -ne $expectedPackageNumber -or $report.packageMatches -ne 1 -or
    $report.plmLines.Count -ne $expectedLines -or ($report.plmLines | Measure-Object quantity -Sum).Sum -ne $expectedQuantity -or
    $null -eq $report.history -or $null -eq $report.u9ExactReturnedHeaders) {
    throw '正式发布包、冻结数量、回执或 U9C A1 查询已变化。请先检查已导出的核查报告。'
}
if ($AfterUpgrade -and $report.history.Count -eq 1 -and $report.u9Matches -eq 1 -and
    $report.u9ExactReturnedHeaders.Count -eq 1 -and $report.u9Header.organizationCode -eq $expectedOrganization -and
    $report.u9SourceCheck.configuration.server -eq $expectedErp -and
    $report.u9SourceCheck.configuration.enterpriseCode -eq $expectedEnterprise -and
    $report.u9SourceCheck.configuration.organizationCode -eq $expectedOrganization) {
    $previous = $report.history[0]
    if ($previous.status -eq 'Verified' -and $previous.verifiedAt -and $previous.organization -eq $expectedOrganization -and
        @($previous.releasePackageIds).Count -eq 1 -and $previous.releasePackageIds[0] -eq $expectedPackageId -and
        @($previous.managedRows).Count -eq $expectedLines -and $report.u9Lines.Count -eq $expectedLines -and
        ($report.u9Lines | Measure-Object usageQty -Sum).Sum -eq $expectedQuantity) {
        $managed = $previous.managedRows | Select-Object sequence, itemCode, @{ Name = 'quantity'; Expression = { [decimal]$_.quantity } }, unit
        $live = $report.u9Lines | Select-Object sequence, itemCode, @{ Name = 'quantity'; Expression = { [decimal]$_.usageQty } },
            @{ Name = 'unit'; Expression = { $_.issueUomCode } }
        if (!(Compare-Object $managed $live -Property sequence, itemCode, quantity, unit)) {
            Write-Host 'U9C 已有本次补建回执，A1 明细回查一致。'
            return [pscustomobject]@{ status = '已核实'; report = $destination; receipt = $null }
        }
    }
}
if ($null -eq $report.blockers -or $report.blockers.Count -gt 0 -or $report.history.Count -gt 0 -or
    $report.u9ExactReturnedHeaders.Count -ne 0) {
    throw '本次补建存在阻止项或此前的同步记录。请先检查已导出的核查报告。'
}
$source = $report.u9SourceCheck
$currentParentDate = $null
if ($null -ne $source.projectBomA1 -and $source.projectBomA1.Count -eq 1) {
    [DateTimeOffset]$date = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse([string]$source.projectBomA1[0].effectiveDate, [ref]$date)) {
        $currentParentDate = $date.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    }
}
if ($source.configuration.server -ne $expectedErp -or $source.configuration.enterpriseCode -ne $expectedEnterprise -or
    $source.configuration.organizationCode -ne $expectedOrganization -or $null -eq $source.electricalBomAllVersions -or
    $source.electricalBomAllVersions.Count -ne 0 -or $null -eq $source.electricalMaterial -or $source.electricalMaterial.Count -ne 1 -or
    $source.electricalMaterial[0].u9ItemCode -ne $mother -or $source.electricalMaterial[0].u9Specification -ne $projectCode -or
    $currentParentDate -ne $expectedEffectiveDate -or $source.projectBomA1[0].organizationCode -ne $expectedOrganization -or
    $source.projectBomA1[0].itemCode -ne $projectMother -or $source.projectBomA1[0].bomVersionCode -ne $u9Version -or
    $source.projectBomA1[0].status -ne 2 -or
    (@($source.projectBomA1[0].electricalChildSequences) -join ',') -ne $expectedSequence) {
    throw 'U9C 地址、组织、现有料品、版本或项目主 BOM 挂接与核对结果不一致。'
}

$creation = @{
    releasePackageId = $expectedPackageId
    itemCode = $mother
    projectMotherCode = $projectMother
    projectChildSequence = $expectedSequence
    parentEffectiveDate = $expectedEffectiveDate
    u9Server = $expectedErp
    enterpriseCode = $expectedEnterprise
    organizationCode = $expectedOrganization
    expectedLines = $expectedLines
    expectedQuantity = $expectedQuantity
}
$entry = "$path/bom-headers/electrical/historical-create"
$preview = Invoke-Plm "$entry-preview" $creation
$write = $preview.writePreview
if ($preview.releasePackageId -ne $expectedPackageId -or $preview.packageNumber -ne $expectedPackageNumber -or
    $preview.itemCode -ne $mother -or $preview.itemCount -ne $expectedLines -or $preview.totalQuantity -ne $expectedQuantity -or
    $write.operation -notin @('Create', 0) -or $write.addedComponentCount -ne $expectedLines -or
    !$write.requestSha256 -or !$write.requiredConfirmation) { throw '服务端预览已变化，已停止补建。' }

$previewFile = $destination -replace '\.json$', '_预览.json'
$preview | ConvertTo-Json -Depth 18 | Set-Content -LiteralPath $previewFile -Encoding UTF8
Write-Host "补建预览已保存 $previewFile"
Write-Host "将创建 $mother/A1，依据发布包 $expectedPackageNumber，$expectedLines 种物料合计 $expectedQuantity 件。"
if ($AfterUpgrade) { $confirmation = $write.requiredConfirmation }
else { $confirmation = Read-Host "确认执行请输入 $($write.requiredConfirmation)" }
if ($confirmation -cne $write.requiredConfirmation) { throw '确认文字不一致，已取消补建。' }

$result = Invoke-Plm "$entry-execute" @{
    command = $creation
    requestSha256 = $write.requestSha256
    confirmation = $confirmation
}
$receiptFile = $destination -replace '\.json$', '_回执.json'
$result | ConvertTo-Json -Depth 24 | Set-Content -LiteralPath $receiptFile -Encoding UTF8
$verified = @($result.verification.boms | Where-Object {
    $_.itemCode -eq $mother -and $_.bomVersionCode -eq $u9Version -and $_.organizationCode -eq $expectedOrganization
})
if ($verified.Count -ne 1 -or @($verified[0].components | Where-Object { $_ -and $_.isDelete -ne $true }).Count -ne $expectedLines -or
    ($verified[0].components | Where-Object { $_ -and $_.isDelete -ne $true } | Measure-Object usageQty -Sum).Sum -ne $expectedQuantity) {
    throw "补建接口已返回，但回执未能核实目标 A1 和数量。请查看 $receiptFile。"
}
Write-Host "U9C 补建接口已返回回查结果，回执已保存 $receiptFile"
if ($AfterUpgrade) { [pscustomobject]@{ status = '已补建'; report = $destination; receipt = $receiptFile } }
