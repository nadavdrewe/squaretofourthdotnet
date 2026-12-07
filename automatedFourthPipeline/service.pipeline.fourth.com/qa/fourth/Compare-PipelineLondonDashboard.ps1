param(
    [Parameter(Mandatory)] [string] $TransactionsExport,
    [Parameter(Mandatory)] [string] $ProbeEvidence,
    [Parameter(Mandatory)] [string] $FourthPreviewCsv
)

$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture
$j = Get-Content -LiteralPath $ProbeEvidence -Raw | ConvertFrom-Json -DateKind String
$from = [datetimeoffset]::Parse('2026-11-18T04:00:00Z', $culture)
$to = $from.AddDays(1)
if ($j.BrandId -ne 6 -or $j.CredentialId -ne 10 -or $j.Grant -cne 'GrantVerified' -or
    $j.Provisional -ne $false -or $j.MerchantId -cne 'MLQEAGBFY878C' -or
    $j.Sites[0].LocationId -cne 'LCHAV2HR43WPG' -or
    [datetimeoffset]::Parse($j.StartUtc, $culture) -ne $from -or
    [datetimeoffset]::Parse($j.ObservedEndUtc, $culture) -ne $to -or $j.Sites[1].PreviewOnly -ne $true) {
    throw 'Expected the verified, closed Pipeline.London QA read.'
}
$api = $j.Sites[1]
if ((Get-FileHash -LiteralPath $FourthPreviewCsv -Algorithm SHA256).Hash -cne $api.PayloadSha256) {
    throw 'The Fourth CSV bytes do not match the audited preview.'
}
$orders = [Collections.Generic.Dictionary[string,long]]::new([StringComparer]::Ordinal)
$refundByOrder = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$paymentIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$refundIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($p in $api.Payments) {
    if ([string]::IsNullOrWhiteSpace($p.Id) -or !$paymentIds.Add($p.Id) -or
        [string]::IsNullOrWhiteSpace($p.OrderId) -or $null -eq $p.Pence -or $p.Pence -lt 0) {
        throw 'Missing, invalid or duplicate API payment evidence.'
    }
    $orders[$p.OrderId] += [long]$p.Pence
}
foreach ($r in $api.Refunds) {
    if ([string]::IsNullOrWhiteSpace($r.Id) -or !$refundIds.Add($r.Id) -or
        [string]::IsNullOrWhiteSpace($r.OrderId) -or [string]::IsNullOrWhiteSpace($r.PaymentId) -or $r.Pence -le 0 -or
        !$refundByOrder.TryAdd($r.OrderId, $r)) {
        throw 'Missing, invalid or ambiguous API refund evidence.'
    }
}
$counts = @{ Payment = 0; Refund = 0 }
$sums = @{ Payment = 0L; Refund = 0L }
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$skipped = 0
foreach ($row in (Import-Csv -LiteralPath $TransactionsExport -Delimiter ([char]9))) {
    if ($row.Location -cne 'Pipeline.London' -or $row.'Time Zone' -cne 'London' -or $row.'Transaction Status' -cne 'Complete') {
        throw 'The dashboard export includes records outside the expected location, timezone or status.'
    }
    $when = [datetimeoffset]::ParseExact("$($row.Date) $($row.Time) +00:00", 'yyyy-MM-dd HH:mm:ss zzz', $culture)
    if ($when -lt $from -or $when -ge $to) { $skipped++; continue }
    $id = $row.'Transaction ID'
    $kind = $row.'Event Type'
    $money = $row.'Total Collected'
    if ([string]::IsNullOrWhiteSpace($id) -or !$seen.Add($id) -or $money -cnotmatch '^-?£[0-9][0-9,]*\.[0-9]{2}$') {
        throw 'Missing or duplicate dashboard transaction ID, or invalid amount.'
    }
    $pence = [long](100 * [decimal]::Parse(($money -replace '[£,]', ''), $culture))
    if ($kind -ceq 'Payment') {
        if (!$orders.ContainsKey($id) -or $orders[$id] -ne $pence) { throw 'A dashboard payment did not match the API order and amount.' }
    } elseif ($kind -ceq 'Refund') {
        if (!$refundByOrder.ContainsKey($id) -or $refundByOrder[$id].Pence -ne -$pence -or
            $refundByOrder[$id].PaymentId -cne $row.'Payment ID') { throw 'A dashboard refund did not match the API refund order, original payment and amount.' }
    } else { throw 'Unexpected dashboard event type.' }
    $counts[$kind]++
    $sums[$kind] += $pence
}
if ($counts.Payment -ne $orders.Count -or $counts.Refund -ne $refundByOrder.Count -or
    $counts.Payment -eq 0 -or $counts.Refund -eq 0) { throw 'Dashboard and API evidence do not cover the same records.' }
$net = @($api.Audit.Measures | Where-Object Key -CEQ 'net-tenders')
if ($net.Count -ne 1 -or $null -eq $net[0].Fourth -or $net[0].Square -ne $net[0].Fourth) {
    throw 'Closed-check net tenders did not match between raw Square and the Fourth CSV.'
}
$closedPence = [long]([decimal]$net[0].Fourth * 100)
$checks = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$paymentById = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($p in $api.Payments) { $paymentById.Add($p.Id, $p) }
$linkedById = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($p in $api.LinkedPayments) { $linkedById.Add($p.Id, $p) }
foreach ($check in $api.Checks) { $checks.Add($check.Id, $check) }
$refundByCsvId = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($r in $api.Refunds) {
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
        [Text.Encoding]::UTF8.GetBytes("LCHAV2HR43WPG:$($r.Id)")))
    $refundByCsvId.Add('R-' + $digest.Substring(0, 46), $r)
}
function Get-CsvMoney([string] $Value) {
    return [decimal]::Parse($Value, [Globalization.NumberStyles]::AllowLeadingSign -bor
        [Globalization.NumberStyles]::AllowDecimalPoint, $culture)
}
$csv = @(Import-Csv -LiteralPath $FourthPreviewCsv)
$csvIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$opened = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$closed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$csvTender = [Collections.Generic.Dictionary[string,Collections.Generic.List[string]]]::new([StringComparer]::Ordinal)
$csvNet = 0L
$itemPaid = $itemVat = $discount = $checkPaid = $tips = $charges = [decimal]0
foreach ($row in $csv) {
    if ($row.SiteLocationCode -cne 'PREVIEW-ONLY' -or $row.RevenueCentreCode -cne 'QA' -or
        $row.TradingDate -cne '2026-11-18' -or [string]::IsNullOrWhiteSpace($row.TransactionId) -or
        !$csvIds.Add($row.TransactionId)) { throw 'Unexpected CSV scope or duplicate transaction ID.' }
    $kind = $row.TransactionTypeCode
    if ($kind -cne 'TAB_OPEN' -and $row.Currency -cne 'GBP') { throw 'Unexpected CSV currency.' }
    if ($kind -ceq 'TENDER') {
        $pence = [long](100 * (Get-CsvMoney $row.TenderAmount))
        $csvNet += $pence
        if ($row.TenderTypeCode.EndsWith('_REFUND', [StringComparison]::Ordinal)) {
            $r = $null
            if (!$refundByCsvId.TryGetValue($row.TransactionId, [ref]$r) -or
                !$linkedById.ContainsKey($r.PaymentId) -or !$paymentById.ContainsKey($r.PaymentId) -or
                $linkedById[$r.PaymentId].OrderId -cne $row.CheckCode -or $r.Pence -ne -$pence -or
                $row.TenderTypeCode -cne ($paymentById[$r.PaymentId].SourceType + '_REFUND')) {
                throw 'A CSV refund did not match its API refund and original tender.'
            }
            $null = $refundByCsvId.Remove($row.TransactionId)
            continue
        }
        if (!$csvTender.ContainsKey($row.CheckCode)) {
            $csvTender.Add($row.CheckCode, [Collections.Generic.List[string]]::new())
        }
        $csvTender[$row.CheckCode].Add("$($row.TenderTypeCode):$pence")
    }
    if (!$checks.ContainsKey($row.CheckCode)) { throw 'A CSV sales row does not belong to an eligible closed check.' }
    switch -CaseSensitive ($kind) {
        'TAB_OPEN' { if (!$opened.Add($row.CheckCode)) { throw 'Duplicate check opening.' } }
        'TAB_CLOSE' { if (!$closed.Add($row.CheckCode)) { throw 'Duplicate check closing.' }; $checkPaid += Get-CsvMoney $row.PricePaid }
        { $_ -cin 'SALES_ITEM','MODIFIER_ITEM' } { $itemPaid += Get-CsvMoney $row.PricePaid; $itemVat += Get-CsvMoney $row.Tax }
        'DISC_ITEM' { $discount += Get-CsvMoney $row.Deduction }
        'SERVICE_CHARGE' {
            if ($row.SalesItemPLU -ceq 'TIP') { $tips += Get-CsvMoney $row.TenderAmount }
            else { $charges += Get-CsvMoney $row.TenderAmount }
        }
        'TENDER' { }
        default { throw 'Unexpected CSV row type.' }
    }
}
if ($csv.Count -ne $api.Rows -or $opened.Count -ne $checks.Count -or $closed.Count -ne $checks.Count -or
    $refundByCsvId.Count -ne 0 -or $csvNet -ne $closedPence) { throw 'CSV row, check, refund or net coverage differs.' }
foreach ($check in $api.Checks) {
    $expected = @(
        foreach ($id in $check.PaymentIds) {
            if (!$paymentById.ContainsKey($id)) { throw 'No in-window API payment for a closed-check tender.' }
            $p = $paymentById[$id]
            if ($p.OrderId -cne $check.Id) { throw 'API payment belongs to a different order.' }
            "$($p.SourceType):$($p.Pence)"
        }
    )
    $actual = if ($csvTender.ContainsKey($check.Id)) { $csvTender[$check.Id] } else { @() }
    if ((($expected | Sort-Object -CaseSensitive) -join ',') -cne (($actual | Sort-Object -CaseSensitive) -join ',')) {
        throw 'CSV positive tender amounts or methods do not match the underlying closed check.'
    }
}
$measureByKey = @{}
foreach ($m in $api.Audit.Measures) { $measureByKey.Add($m.Key, $m.Square) }
foreach ($m in @{
    gross = $itemPaid - $itemVat + $discount; 'net-items' = $itemPaid - $itemVat; discounts = $discount
    'item-tax' = $itemVat; 'check-total' = $checkPaid; tips = $tips; 'service-charges' = $charges
}.GetEnumerator()) {
    if (!$measureByKey.ContainsKey($m.Key) -or [decimal]$measureByKey[$m.Key] -ne $m.Value) {
        throw "CSV aggregate does not match Square: $($m.Key)."
    }
}
$paidOpenPence = 0L
foreach ($order in $api.SourceOrderStatus) {
    if ($order.State -cne 'OPEN' -or $null -ne $order.ClosedAt -or $order.Pence -le 0 -or
        !$orders.ContainsKey($order.OrderId) -or $orders[$order.OrderId] -ne $order.Pence -or
        $order.OrderId -cin $api.Checks.Id) { throw 'An excluded payment is not a verified paid-open order.' }
    $paidOpenPence += [long]$order.Pence
}
if ($sums.Payment + $sums.Refund - $paidOpenPence -ne $closedPence) {
    throw 'The dashboard-to-Fourth cash difference is not fully explained by verified paid-open orders.'
}
[pscustomobject] @{
    DashboardPaymentEvents = $counts.Payment
    ApiPaymentRecords = $paymentIds.Count
    ApiSplitPaymentOrders = @($api.Payments | Group-Object OrderId -CaseSensitive | Where-Object Count -gt 1).Count
    RefundEventsMatched = $counts.Refund
    CapturedPence = $sums.Payment
    RefundedPence = -$sums.Refund
    NetCollectedPence = $sums.Payment + $sums.Refund
    PaidOpenPence = $paidOpenPence
    FourthClosedNetPence = $closedPence
    FourthRowsChecked = $csv.Count
    FourthChecksMatched = $checks.Count
    UnexplainedPence = $sums.Payment + $sums.Refund - $paidOpenPence - $closedPence
    RemainingDetailIssues = $api.DetailIssueCount
    OutsideWindow = $skipped
}
