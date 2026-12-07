param([Parameter(Mandatory)][string] $OrdersCapture, [switch] $CompareReverseDiscountOrder)

# QA calculation only. Does not produce or alter the Fourth CSV or enable dispatch.
$ErrorActionPreference = 'Stop'
$expectedHash = '01DC9185B67177FD7AEEB037A690D0D9238B5ADFBB6E99EEB24144F6303D7420'
if ((Get-FileHash -LiteralPath $OrdersCapture -Algorithm SHA256).Hash -cne $expectedHash) {
    throw 'Use the complete verified Pipeline.London 18 November order capture.'
}

function Split-Pence([long] $amount, [long[]] $weights) {
    $total = [decimal]($weights | Measure-Object -Sum).Sum
    if ($amount -lt 0 -or $amount -gt $total -or @($weights | Where-Object { $_ -lt 0 }).Count) { throw 'Invalid component split basis.' }
    $allocated = [long[]]::new($weights.Count)
    if ($amount -eq 0) { return ,$allocated }
    $remainders = for ($i = 0; $i -lt $weights.Count; $i++) {
        $numerator = [decimal]$amount * $weights[$i]
        $allocated[$i] = [long][decimal]::Floor($numerator / $total)
        [pscustomobject]@{Index=$i; Remainder=$numerator % $total}
    }
    $left = $amount - ($allocated | Measure-Object -Sum).Sum
    $ranked = @($remainders | Sort-Object @{Expression='Remainder';Descending=$true}, @{Expression='Index';Descending=$false})
    for ($i = 0; $i -lt $left; $i++) { $allocated[$ranked[$i].Index]++ }
    return ,$allocated
}

function Read-Pence($money) {
    if ($null -eq $money -or $money.currency -cne 'GBP' -or $null -eq $money.amount -or $money.amount -lt 0 -or
        [decimal]$money.amount -ne [decimal]::Truncate([decimal]$money.amount)) { throw 'Expected explicit nonnegative GBP money.' }
    [long]$money.amount
}

$orders = (Get-Content -LiteralPath $OrdersCapture -Raw | ConvertFrom-Json).orders
$audit = foreach ($order in $orders) {
    foreach ($line in $order.line_items) {
        $mods = @($line.modifiers | Where-Object { $_.total_price_money.amount -gt 0 })
        if ($mods.Count -eq 0 -or ($line.total_money.amount -eq 0) -or
            ($line.total_tax_money.amount -eq 0 -and $line.total_discount_money.amount -eq 0)) { continue }
        if ($order.location_id -cne 'LCHAV2HR43WPG' -or $order.state -cne 'COMPLETED' -or
            $line.total_service_charge_money.amount -gt 0 -or $line.applied_service_charges.Count -gt 0) { throw 'Unexpected order scope or charge.' }
        $modById = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach ($m in $mods) {
            if ([string]::IsNullOrWhiteSpace($m.uid) -or !$modById.TryAdd($m.uid,$m)) { throw 'Missing or duplicate modifier identity.' }
        }
        $ids = [string[]]@($modById.Keys)
        [Array]::Sort($ids,[StringComparer]::Ordinal)
        $qty = [decimal]::Parse($line.quantity,[Globalization.CultureInfo]::InvariantCulture)
        $baseGross = (Read-Pence $line.base_price_money) * $qty
        if ($qty -le 0 -or $baseGross -ne [decimal]::Truncate($baseGross)) { throw 'Gross parent amount must be exact in pence.' }
        $gross = [long[]](@($baseGross) + @($ids | ForEach-Object { Read-Pence $modById[$_].total_price_money }))
        $paid = [long[]]$gross.Clone()
        $vat = Read-Pence $line.total_tax_money
        $discount = Read-Pence $line.total_discount_money
        $allocations = @()
        foreach ($applied in $line.applied_discounts) {
            $definition = @($order.discounts | Where-Object uid -ceq $applied.discount_uid)
            if ($definition.Count -ne 1 -or $definition[0].type -cnotin 'FIXED_AMOUNT','FIXED_PERCENTAGE') { throw 'Unexpected Square discount rule.' }
            $amount = Read-Pence $applied.applied_money
            $split = Split-Pence $amount $paid
            for ($i=0; $i -lt $paid.Count; $i++) { $paid[$i] -= $split[$i] }
            $allocations += [pscustomobject]@{DiscountUid=$applied.discount_uid; AmountPence=$amount; Components=$split}
        }
        if (($allocations.AmountPence | Measure-Object -Sum).Sum -ne $discount -or
            ($paid | Measure-Object -Sum).Sum -ne (Read-Pence $line.total_money)) { throw 'Candidate discount or paid amount does not tie to Square.' }
        if ($vat -gt 0) {
            $appliedTaxes = @($line.applied_taxes)
            $taxDefinition = @($order.taxes | Where-Object uid -ceq $appliedTaxes[0].tax_uid)
            if ($appliedTaxes.Count -ne 1 -or $taxDefinition.Count -ne 1 -or $taxDefinition[0].type -cne 'INCLUSIVE' -or
                (Read-Pence $appliedTaxes[0].applied_money) -ne $vat) { throw 'Candidate only covers one verified inclusive VAT rule.' }
        }
        $tax = Split-Pence $vat $paid
        if (($tax | Measure-Object -Sum).Sum -ne $vat) { throw 'Candidate VAT does not tie to Square.' }
        $reverse = $null
        if ($CompareReverseDiscountOrder -and $allocations.Count -gt 1) {
            $reversePaid = [long[]]$gross.Clone()
            $reverseAllocations = @()
            $discountAttributionChanged = $false
            for ($k = $allocations.Count - 1; $k -ge 0; $k--) {
                $entry = $allocations[$k]
                $part = Split-Pence $entry.AmountPence $reversePaid
                for ($i = 0; $i -lt $reversePaid.Count; $i++) {
                    $reversePaid[$i] -= $part[$i]
                    if ($entry.Components[$i] -ne $part[$i]) { $discountAttributionChanged = $true }
                }
                $reverseAllocations += [pscustomobject]@{DiscountUid=$entry.DiscountUid; AmountPence=$entry.AmountPence; Components=$part}
            }
            $reverseVat = Split-Pence $vat $reversePaid
            if (($reversePaid | Measure-Object -Sum).Sum -ne ($paid | Measure-Object -Sum).Sum -or
                ($reverseVat | Measure-Object -Sum).Sum -ne $vat) { throw 'Alternative sequence did not preserve line totals.' }
            $reverse = [pscustomobject]@{
                AttributionChanged=$discountAttributionChanged
                PaidChanged=($reversePaid -join ',') -cne ($paid -join ',')
                VatChanged=($reverseVat -join ',') -cne ($tax -join ',')
                PaidPence=$reversePaid; VatPence=$reverseVat; Discounts=$reverseAllocations
            }
        }
        [pscustomobject]@{
            Status='Unapproved QA candidate'; OrderId=$order.id; LineId=$line.uid; ModifierUids=$ids
            Case=if ($vat -gt 0 -and $discount -gt 0) {'VAT and discount'} elseif ($vat -gt 0) {'VAT only'} else {'Discount only'}
            GrossPence=$gross; PaidPence=$paid; VatPence=$tax; Discounts=$allocations; ReverseOrder=$reverse
        }
    }
}
if ($audit.Count -ne 55) { throw 'Candidate did not cover the 55 held lines in the verified capture.' }
$audit
