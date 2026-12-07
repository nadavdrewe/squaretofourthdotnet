param([Parameter(Mandatory)] [string] $ProbeEvidence)

$ErrorActionPreference = 'Stop'
$expected = '58371246A1C95BC502E0A42612A74BD06A6EBBAF83A887408DD1DD47AD2A958F'
if ((Get-FileHash -LiteralPath $ProbeEvidence -Algorithm SHA256).Hash -cne $expected) {
    throw 'Expected the original read-only Pipeline.London modifier diagnostic. Do not substitute a different day or scope.'
}
$source = Get-Content -LiteralPath $ProbeEvidence -Raw | ConvertFrom-Json
$lines = @($source.Sites[1].ModifierInputs)
$culture = [Globalization.CultureInfo]::InvariantCulture
$keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$review = foreach ($line in $lines) {
    if ([string]::IsNullOrWhiteSpace($line.OrderId) -or [string]::IsNullOrWhiteSpace($line.Uid) -or
        !$keys.Add("$($line.OrderId):$($line.Uid)")) { throw 'Missing or duplicate Square line identity.' }
    $parent = [decimal]::Parse($line.Quantity, $culture) * [decimal]$line.BasePriceMoney.Amount
    $modifier = ($line.Modifiers.TotalPriceMoney.Amount | Measure-Object -Sum).Sum -as [decimal]
    $paid = [decimal]$line.TotalMoney.Amount
    $vat = [decimal]$line.TotalTaxMoney.Amount
    $discount = [decimal]$line.TotalDiscountMoney.Amount
    if ($modifier -le 0 -or $parent -lt 0 -or $paid -lt 0 -or $vat -lt 0 -or $discount -lt 0 -or
        $parent + $modifier - $discount -ne $paid -or $line.TotalServiceChargeMoney.Amount -gt 0) {
        throw 'The saved diagnostic is not an inclusive/zero-VAT, nonnegative, no-service-charge component example.'
    }
    $case = if ($paid -eq 0 -and $vat -eq 0 -and $discount -eq $parent + $modifier) { 'Full comp' }
        elseif ($vat -gt 0 -and $discount -gt 0) { 'Taxed and discounted' }
        elseif ($vat -gt 0) { 'Taxed, no discount' }
        elseif ($discount -gt 0) { 'Untaxed discount' }
        else { 'No VAT or discount' }
    [pscustomobject]@{
        Case = $case; OrderId = $line.OrderId; LineId = $line.Uid
        ParentGrossPence = $parent; ModifierGrossPence = $modifier
        LinePaidPence = $paid; LineVatPence = $vat; LineDiscountPence = $discount
        MinModifierDiscountPence = [Math]::Max([decimal]0, $discount - $parent)
        MaxModifierDiscountPence = [Math]::Min($modifier, $discount)
        AppliedDiscountReferencesAvailable = $null -ne $line.AppliedDiscounts
    }
}

$expectedCounts = @{ 'Full comp' = 1; 'Taxed and discounted' = 16; 'Taxed, no discount' = 16;
    'Untaxed discount' = 16; 'No VAT or discount' = 16 }
foreach ($group in ($review | Group-Object Case)) {
    if ($expectedCounts[$group.Name] -ne $group.Count) { throw "Unexpected count for $($group.Name)." }
}
if ($review.Count -ne 65) { throw 'Unexpected modifier line count.' }
$review | Sort-Object Case, OrderId, LineId
