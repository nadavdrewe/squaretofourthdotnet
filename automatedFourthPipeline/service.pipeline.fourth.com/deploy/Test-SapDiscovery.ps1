#requires -Version 7.0
param(
    [string]$BaseUrl = 'https://squaresap.store',
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z]{6}$')]
    [string]$AccessCode,
    [switch]$RequireModel
)
$ErrorActionPreference = 'Stop'
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$testCompany = 'DEPLOYMENT TEST SAP 20260920'
function Fetch([string]$path) { Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $path) -WebSession $session -TimeoutSec 30 }
function Token($response) {
    $match = [regex]::Match($response.Content, 'name="__RequestVerificationToken"[^>]*value="([^"]+)"')
    if (-not $match.Success) { throw 'Missing antiforgery token.' }
    [Net.WebUtility]::HtmlDecode($match.Groups[1].Value)
}
function Assert($condition, [string]$message) { if (-not $condition) { throw $message }; Write-Output "PASS $message" }
$landing = Fetch '/'
Assert ($landing.Content.Contains('Turn every sale into')) 'SAP hostname root serves the SAP landing page'
$isolated = Fetch '/Onboarding'
$isolatedPath = $isolated.BaseResponse.RequestMessage.RequestUri.AbsolutePath
Assert ($isolatedPath -eq '/sap' -and $isolated.Content.Contains('Turn every sale into')) 'SAP hostname redirects shared portal routes to the SAP entry point'
$start = Fetch '/sap/requirements'
Assert ($start.Content.Contains('name="accessCode"') -and $start.Content.Contains('Six-letter access code')) 'Workspace creation requires an issued access code'
$missingCode = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/requirements') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken = (Token $start); company = 'BLOCKED TEST'; contact = 'Integration test'; email = 'integration-test@example.invalid'
}
Assert ($missingCode.Content.Contains('valid six-letter access code') -and -not $missingCode.Content.Contains('project-reference')) 'Workspace creation rejects a missing access code'
$invalidStart = Fetch '/sap/requirements'
$invalidCode = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/requirements') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken = (Token $invalidStart); accessCode = 'AAAAAA'; company = 'BLOCKED TEST'; contact = 'Integration test'; email = 'integration-test@example.invalid'
}
Assert ($invalidCode.Content.Contains('invalid or has already been used') -and -not $invalidCode.Content.Contains('project-reference')) 'Workspace creation rejects an unissued access code'
$start = Fetch '/sap/requirements'
$created = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/requirements') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken = (Token $start); accessCode = $AccessCode.ToUpperInvariant(); company = $testCompany; contact = 'Integration test'; email = 'integration-test@example.invalid'
}
$idMatch = [regex]::Match($created.Content, '<code\s+id="project-reference">([A-Fa-f0-9]+)</code>')
$secretMatch = [regex]::Match($created.Content, '<code\s+id="private-access-code">([A-Fa-f0-9]+)</code>')
Assert ($idMatch.Success -and $secretMatch.Success) 'Workspace created with private resume details'
$id = $idMatch.Groups[1].Value
$secret = $secretMatch.Groups[1].Value
Write-Output "TEST_DOCUMENT=$id"
$reuseSession = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$reuseStart = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/requirements') -WebSession $reuseSession -TimeoutSec 30
$reusedCode = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/requirements') -Method Post -WebSession $reuseSession -Body @{
    __RequestVerificationToken = (Token $reuseStart); accessCode = $AccessCode.ToLowerInvariant(); company = 'BLOCKED REUSE TEST'; contact = 'Integration test'; email = 'integration-test@example.invalid'
}
Assert ($reusedCode.Content.Contains('invalid or has already been used') -and -not $reusedCode.Content.Contains('project-reference')) 'Access codes are case-insensitive and single-use'
$prefix = '/sap/requirements/' + $id
$anonymous = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/export/json') -SkipHttpErrorCheck -MaximumRedirection 5
Assert (-not $anonymous.Content.Contains('integration-test@example.invalid')) 'Anonymous requests cannot export another project'
$first = Fetch ($prefix + '/0')
Assert ($first.Content.Contains('v0</span>') -and -not $first.Content.Contains('v@d.Revision')) 'Revision badge renders its saved number'
Assert ($first.Content.Contains('name="answers[square.channels]"')) 'Schema v5 Square channel question is rendered'
Assert ($first.Content.Contains('name="answers[sap.authentication]"') -and $first.Content.Contains('Other - please specify')) 'Constrained questions render dropdowns with a free-text Other path'
Assert ($first.Content.Contains('data-assistant-next-missing')) 'Assistant next-unanswered navigation is rendered'
$badCsrf = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/0') -Method Post -WebSession $session -Body @{actor='test';revision=0;action='save'} -SkipHttpErrorCheck
Assert ($badCsrf.StatusCode -eq 400) 'Save requires antiforgery token'
$assistantResponse = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/0/assistant') -Method Post -WebSession $session `
    -ContentType 'application/json' -Headers @{ RequestVerificationToken = (Token $first) } `
    -Body (@{ message='Explain the first missing decision without inventing an answer.'; mode='review'; fieldId=''; draftAnswers=@{}; history=@() } | ConvertTo-Json -Depth 5)
$assistantReply = $assistantResponse.Content | ConvertFrom-Json
Assert ($assistantReply.promptVersion -eq 'sap-guide-4' -and $assistantReply.contextVersion -eq '5') 'Live assistant uses prompt version 4 and context version 5'
Assert (-not [string]::IsNullOrWhiteSpace($assistantReply.answer)) 'Live requirements guide returned an answer'
if ($RequireModel) {
    Assert (-not $assistantReply.isFallback) 'Live requirements guide returned a model-backed answer'
}
$review = Fetch ($prefix + '/6')
$incomplete = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/6') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken=(Token $review); revision=0; actor='Integration test'; action='submit'; confirm='yes'
}
Assert ($incomplete.Content.Contains('is required.')) 'Incomplete submission blocked'
for ($step=0; $step -lt 6; $step++) {
    $page = Fetch ($prefix + '/' + $step)
    $export = (Fetch ($prefix + '/export/json')).Content | ConvertFrom-Json
    $data = @{__RequestVerificationToken=(Token $page); revision=$export.document.Revision; actor='Deployment test / integration'; action='next'}
    # Include conditionally hidden controls: choosing a parent option reveals them in the browser.
    foreach ($match in [regex]::Matches($page.Content, 'name="answers\[([^\]]+)\]"')) {
        $fieldId = $match.Groups[1].Value
        $escaped = [regex]::Escape($fieldId)
        $control = [regex]::Match($page.Content, '<(input|select|textarea)[^>]*name="answers\[' + $escaped + '\]"[^>]*>')
        $value = 'Test requirement - no live posting'
        if ($control.Groups[1].Value -eq 'select') {
            $select = [regex]::Match($page.Content.Substring($control.Index), '^<select.*?</select>', 'Singleline').Value
            $value = [Net.WebUtility]::HtmlDecode([regex]::Match($select, '<option value="([^"]+)"').Groups[1].Value)
        }
        if ($control.Value.Contains('type="number"')) { $value = '10' }
        if ($control.Value.Contains('type="date"')) { $value = '2026-12-31' }
        if ($fieldId.EndsWith('.actions')) { $value = 'None' }
        if ($fieldId -eq 'sap.authentication') { $value = 'Other' }
        if ($fieldId -eq 'sap.authenticationOther') { $value = 'Approved test authentication method' }
        $data['answers[' + $fieldId + ']'] = $value
    }
    $saved = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/' + $step) -Method Post -WebSession $session -Body $data
    Assert ($saved.Content.Contains('Status: Draft.')) "Section $step saved"
    if ($step -eq 2) {
        $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
        $resumeDraft = Fetch '/sap/requirements'
        $draft = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/resume') -Method Post -WebSession $session -Body @{
            __RequestVerificationToken=(Token $resumeDraft); reference=$id; code=$secret
        }
        Assert ($draft.Content.Contains('Section 4 of 6')) 'Partially completed draft resumes at the next saved section'
    }
    if ($step -eq 0) {
        $conflict = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/0') -Method Post -WebSession $session -Body $data -SkipHttpErrorCheck
        Assert ($conflict.StatusCode -eq 409) 'Stale revisions cannot overwrite newer answers'
    }
}
$review = Fetch ($prefix + '/6')
$export = (Fetch ($prefix + '/export/json')).Content | ConvertFrom-Json
Assert ($export.validation.Count -eq 0) 'All required answers validated'
Assert ($export.document.Answers.'sap.authentication' -eq 'Other' -and $export.document.Answers.'sap.authenticationOther' -eq 'Approved test authentication method') 'Other selection and free-text detail persist together'
$submitted = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/6') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken=(Token $review); revision=$export.document.Revision; actor='Deployment test'; action='submit'; confirm='yes'
}
Assert ($submitted.Content.Contains('Status: Submitted.')) 'Completed requirements submitted for review'
$export = (Fetch ($prefix + '/export/json')).Content | ConvertFrom-Json
Assert ($export.history.Count -eq 7) 'Every save and submission has an audit version'
$csv = Fetch ($prefix + '/export/csv')
Assert ($csv.Content.Contains('mapping.products')) 'Mapping and decision CSV export available'
$pdf = Fetch ($prefix + '/export/pdf')
Assert ($pdf.Headers['Content-Type'] -match 'application/pdf') 'PDF download has correct content type'
Assert ([Text.Encoding]::ASCII.GetString([byte[]]$pdf.Content, 0, 5) -eq '%PDF-') 'PDF download contains a real PDF document'
$anonymousPdf = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/export/pdf') -SkipHttpErrorCheck
Assert ($anonymousPdf.Headers['Content-Type'] -notmatch 'application/pdf') 'Private PDF cannot be downloaded anonymously'
$forgedApproval = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + $prefix + '/6') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken=(Token (Fetch ($prefix + '/6'))); revision=$export.document.Revision; actor='Test'; action='approve'
} -SkipHttpErrorCheck
Assert (-not $forgedApproval.Content.Contains('Status: Approved.')) 'Customer cannot grant administrator approval'
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$resume = Fetch '/sap/requirements'
$wrongCode = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/resume') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken=(Token $resume); reference=$id; code='INVALID'
}
Assert ($wrongCode.Content.Contains('reference or access code is incorrect')) 'Incorrect resume code is rejected'
$resumed = Invoke-WebRequest -UseBasicParsing -Uri ($BaseUrl + '/sap/resume') -Method Post -WebSession $session -Body @{
    __RequestVerificationToken=(Token $resume); reference=$id.ToUpperInvariant(); code=$secret.ToLowerInvariant()
}
Assert ($resumed.Content.Contains($testCompany) -and $resumed.Content.Contains('Submitted')) 'Fresh session resumes persisted answers with code'
Assert ($resumed.Content.Contains('Review the decisions, not just the fields.')) 'Resume returns to last saved review section'
$restored = (Fetch ($prefix + '/export/json')).Content | ConvertFrom-Json
Assert ($restored.document.Revision -eq $export.document.Revision) 'Resume does not change the saved revision'
Assert (($restored.document.Answers | ConvertTo-Json -Compress) -eq ($export.document.Answers | ConvertTo-Json -Compress)) 'All saved answers survive a fresh-session resume'
Write-Output "TEST_DOCUMENT=$id"
