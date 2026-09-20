using System.Linq;
using NUnit.Framework;
using web.pipeline.fourth.com.Models;

namespace tests.domain.pipelines.fourth.com;

public sealed class SapDiscoverySchemaTests
{
    [Test]
    public void AccessCodesAreSixUppercaseLettersAndNormalizeCustomerInput()
    {
        var generated = Enumerable.Range(0, 100).Select(_ => SapAccessCodeRules.Generate()).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(generated, Has.All.Matches<string>(code => code.Length == 6 && code.All(char.IsAsciiLetterUpper)));
            Assert.That(generated.Distinct().Count(), Is.GreaterThan(95));
            Assert.That(SapAccessCodeRules.Normalize(" abcdEf "), Is.EqualTo("ABCDEF"));
            Assert.That(SapAccessCodeRules.IsValid("abcdef"), Is.True);
            Assert.That(SapAccessCodeRules.IsValid("ABCDE1"), Is.False);
            Assert.That(SapAccessCodeRules.IsValid("ABCDE"), Is.False);
        });
    }
    [Test]
    public void OnlyRelevantFollowUpQuestionsApply()
    {
        var d = new SapDiscovery();
        d.Answers["inventory.direction"] = "No quantity synchronisation";
        d.Answers["posting.model"] = "Aggregated inventory and finance";
        d.Answers["finance.payouts"] = "Existing finance process handles settlement";
        var ids = SapDiscoverySchema.Applicable(d).Select(q => q.Id).ToArray();
        Assert.That(ids, Does.Not.Contain("inventory.frequency"));
        Assert.That(ids, Does.Not.Contain("inventory.quantity"));
        Assert.That(ids, Does.Not.Contain("posting.recovery"));
        Assert.That(ids, Does.Not.Contain("finance.clearing"));
        Assert.That(ids, Does.Contain("finance.settlementOwner"));
        d.Answers["inventory.direction"] = "SAP to Square";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Contain("inventory.quantity"));

        d.Answers["detail.customer"] = "Generic cash customer";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Not.Contain("detail.customerRule"));
        d.Answers["detail.customer"] = "Identified Business Partner";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Contain("detail.customerRule"));

        d.Answers["mapping.actions"] = "None";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Not.Contain("mapping.actionOwner"));
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Not.Contain("mapping.due"));
        d.Answers["mapping.actions"] = "Confirm finance mappings";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Contain("mapping.actionOwner"));
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Contain("mapping.due"));
    }

    [Test]
    public void ResumePositionSurvivesSerializationAndLegacyDocumentsDefaultToStart()
    {
        var d = new SapDiscovery { LastStep = 4 };
        var json = System.Text.Json.JsonSerializer.Serialize(d);
        Assert.That(System.Text.Json.JsonSerializer.Deserialize<SapDiscovery>(json).LastStep, Is.EqualTo(4));
        Assert.That(System.Text.Json.JsonSerializer.Deserialize<SapDiscovery>("{}").LastStep, Is.Zero);
    }

    [Test]
    public void ReopeningReturnsToTheFirstIncompleteSection()
    {
        var d = new SapDiscovery();
        Assert.That(SapDiscoverySchema.FirstIncompleteStep(d), Is.Zero);
        foreach (var question in SapDiscoverySchema.Phases[0].Questions)
            d.Answers[question.Id] = question.Options?.FirstOrDefault() ?? (question.Id.EndsWith(".actions") ? "None" : "Confirmed");
        Assert.That(SapDiscoverySchema.FirstIncompleteStep(d), Is.EqualTo(1));
    }

    [Test]
    public void RevisionChangesUseQuestionLabelsAndIncludeClearedAnswers()
    {
        var previous = new SapDiscovery();
        previous.Answers["sap.release"] = "S/4HANA 2022";
        previous.Answers["sap.modules"] = "FI, MM";
        var current = new SapDiscovery();
        current.Answers["sap.release"] = "S/4HANA 2023 FPS02";
        current.Answers["sap.deployment"] = "Private Cloud";
        var changes = SapDiscoverySchema.Changes(current, previous);
        Assert.That(changes, Has.Count.EqualTo(3));
        Assert.That(changes.Single(change => change.FieldId == "sap.release").Label, Is.EqualTo("Exact SAP release and support level"));
        Assert.That(changes.Single(change => change.FieldId == "sap.modules").After, Is.Empty);
        Assert.That(changes.Single(change => change.FieldId == "sap.deployment").Before, Is.Empty);
    }

    [Test]
    [Platform("Win")]
    public void PdfExportPaginatesLongAnswersAndProducesAReadableDocument()
    {
        var d = new SapDiscovery { Company = "PDF verification / Example restaurant", Contact = "SAP owner", Email = "test@example.invalid" };
        foreach (var q in SapDiscoverySchema.Phases.SelectMany(p => p.Questions))
            d.Answers[q.Id] = q.Options?.FirstOrDefault() ?? "Requirement reviewed with the responsible owner.";
        d.Answers["mapping.products"] = string.Join("\n", Enumerable.Range(1, 100).Select(i => "SKU-" + i + " | MATERIAL-" + i + " | EA | approved product mapping"));
        d.Answers["landscape.evidence"] = "https://example.invalid/" + new string('a', 400);
        var bytes = web.pipeline.fourth.com.Services.SapRequirementsPdf.Generate(d, System.Array.Empty<SapRevision>());
        Assert.That(System.Text.Encoding.ASCII.GetString(bytes, 0, 5), Is.EqualTo("%PDF-"));
        using var stream = new System.IO.MemoryStream(bytes);
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(stream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.That(pdf.PageCount, Is.GreaterThanOrEqualTo(8));
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(TestContext.CurrentContext.WorkDirectory, "sap-requirements-verification.pdf"), bytes);
    }
    [Test]
    public void FieldIdentifiersAreUniqueAndConditionsReferenceRealChoices()
    {
        var fields = SapDiscoverySchema.Phases.SelectMany(p => p.Questions).ToArray();
        Assert.That(fields.Select(q => q.Id).Distinct().Count(), Is.EqualTo(fields.Length));
        foreach (var q in fields.Where(q => q.When != null))
        {
            var dependency = fields.Single(f => f.Id == q.When);
            if (dependency.Options != null)
                Assert.That(dependency.Options, Does.Contain(q.EqualsValue));
            else
                Assert.That(q.NotEquals && q.EqualsValue == "None", Is.True,
                    $"Free-text condition on {q.Id} must use the supported non-empty/non-None rule.");
        }
    }

    [Test]
    public void QuestionGroupsCoverEveryFieldExactlyOnce()
    {
        Assert.That(SapDiscoverySchema.Version, Is.EqualTo(5));
        foreach (var phase in SapDiscoverySchema.Phases)
        {
            var grouped = SapDiscoverySchema.GroupsFor(phase).SelectMany(group => group.FieldIds).ToArray();
            Assert.That(grouped.Distinct().Count(), Is.EqualTo(grouped.Length), phase.Id + " contains a field in more than one group.");
            Assert.That(grouped, Is.EquivalentTo(phase.Questions.Select(question => question.Id)), phase.Id + " group coverage is incomplete.");
        }
    }
    [Test]
    public void DraftAllowsMissingAnswersButSubmissionDoesNot()
    {
        Assert.That(SapDiscoverySchema.Validate(new(), false), Is.Empty);
        Assert.That(SapDiscoverySchema.Validate(new(), true), Is.Not.Empty);
    }
    [TestCase("posting.invoices", "Yes")]
    [TestCase("finance.documents", "Receipt-level billing")]
    [TestCase("detail.level", "Receipt line")]
    public void AggregatePostingRejectsReceiptRequirements(string field, string value)
    {
        var d = new SapDiscovery();
        d.Answers["posting.model"] = "Aggregated inventory and finance";
        d.Answers[field] = value;
        Assert.That(SapDiscoverySchema.Validate(d, false), Is.Empty, "Drafts may contain decisions still being reconciled.");
        Assert.That(SapDiscoverySchema.Validate(d, true), Has.Some.Contains("conflicts"));
    }

    [Test]
    public void RealTimePostingRejectsFileCapture()
    {
        var d = new SapDiscovery();
        d.Answers["posting.frequency"] = "Real-time";
        d.Answers["posting.capture"] = "Approved file handoff";
        Assert.That(SapDiscoverySchema.Validate(d, true), Has.Some.Contains("Real-time posting conflicts"));
    }

    [Test]
    public void SquareInventoryOwnershipRejectsAuthoritativeSapPublishing()
    {
        var d = new SapDiscovery();
        d.Answers["inventory.owner"] = "Square";
        d.Answers["inventory.direction"] = "SAP to Square";
        Assert.That(SapDiscoverySchema.Validate(d, true), Has.Some.Contains("Square cannot be the inventory system of record"));
    }

    [TestCase("SAP retail POS pipeline", "Summarised journals")]
    [TestCase("Receipt document chain", "Retail pipeline documents")]
    public void RetailPostingAndFinanceDocumentModelsMustAgree(string postingModel, string financeDocuments)
    {
        var d = new SapDiscovery();
        d.Answers["posting.model"] = postingModel;
        d.Answers["finance.documents"] = financeDocuments;
        Assert.That(SapDiscoverySchema.Validate(d, true), Has.Some.Contains("retail"));
    }
    [Test]
    public void HiddenFieldsAreNotRequiredAndOpenActionsNeedOwners()
    {
        var d = new SapDiscovery();
        d.Answers["inventory.owner"] = "SAP";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Not.Contain("inventory.boundary"));
        d.Answers["inventory.owner"] = "Split by location";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(q => q.Id), Does.Contain("inventory.boundary"));
        d.Answers["inventory.actions"] = "Check stock owner";
        Assert.That(SapDiscoverySchema.Validate(d, true), Has.Some.Contains("open actions need an owner"));
    }
    [Test]
    public void InvalidOptionsAndNegativeVolumesAreRejected()
    {
        var d = new SapDiscovery();
        d.Answers["sap.product"] = "invented";
        d.Answers["volume.daily"] = "-1";
        Assert.That(SapDiscoverySchema.Validate(d, false), Has.Count.EqualTo(2));
    }

    [Test]
    public void EveryOtherChoiceHasARequiredFreeTextFollowUp()
    {
        var fields = SapDiscoverySchema.Phases.SelectMany(phase => phase.Questions).ToArray();
        foreach (var choice in fields.Where(question => question.Options?.Contains("Other") == true))
        {
            var followUps = fields.Where(question => question.When == choice.Id && question.EqualsValue == "Other").ToArray();
            Assert.That(followUps, Has.Length.EqualTo(1), choice.Id + " must have one Other detail field.");
            Assert.That(followUps[0].Required, Is.True, choice.Id + " Other detail must be required.");
            Assert.That(followUps[0].Type, Is.EqualTo("text"), choice.Id + " Other detail must accept free text.");
        }
    }

    [Test]
    public void OtherFollowUpsAreRequiredOnlyWhenOtherIsSelected()
    {
        var d = new SapDiscovery();
        d.Answers["sap.authentication"] = "OAuth 2.0";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(question => question.Id), Does.Not.Contain("sap.authenticationOther"));

        d.Answers["sap.authentication"] = "Other";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(question => question.Id), Does.Contain("sap.authenticationOther"));
        Assert.That(SapDiscoverySchema.Validate(d, true), Has.Some.EqualTo("Describe the SAP authentication method is required."));
    }

    [Test]
    public void NestedOtherFollowUpsRespectTheirParentCondition()
    {
        var d = new SapDiscovery();
        d.Answers["posting.model"] = "Receipt document chain";
        d.Answers["posting.retailProduct"] = "Other";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(question => question.Id), Does.Not.Contain("posting.retailProductOther"));

        d.Answers["posting.model"] = "SAP retail POS pipeline";
        Assert.That(SapDiscoverySchema.Applicable(d).Select(question => question.Id), Does.Contain("posting.retailProductOther"));
    }

    [Test]
    public void LegacyFreeTextChoicesMigrateToOtherWithoutLosingTheirAnswers()
    {
        var d = new SapDiscovery();
        d.Answers["sap.authentication"] = "Client-specific SSO exchange";
        d.Answers["posting.model"] = "SAP retail POS pipeline";
        d.Answers["posting.retailProduct"] = "Client retail add-on";
        d.Answers["inventory.direction"] = "SAP to Square";
        d.Answers["inventory.frequency"] = "Every ten minutes after opening";
        d.Answers["inventory.negative"] = "Use the client's exception workflow";
        d.Answers["inventory.batchSerial"] = "Lot code for selected categories";

        Assert.That(SapDiscoverySchema.UpgradeLegacyAnswers(d), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(d.Answer("sap.authentication"), Is.EqualTo("Other"));
            Assert.That(d.Answer("sap.authenticationOther"), Is.EqualTo("Client-specific SSO exchange"));
            Assert.That(d.Answer("posting.retailProduct"), Is.EqualTo("Other"));
            Assert.That(d.Answer("posting.retailProductOther"), Is.EqualTo("Client retail add-on"));
            Assert.That(d.Answer("inventory.frequencyOther"), Is.EqualTo("Every ten minutes after opening"));
            Assert.That(d.Answer("inventory.negativeOther"), Is.EqualTo("Use the client's exception workflow"));
            Assert.That(d.Answer("inventory.batchSerialOther"), Is.EqualTo("Lot code for selected categories"));
        });
        Assert.That(SapDiscoverySchema.Validate(d, false), Is.Empty);
        Assert.That(SapDiscoverySchema.UpgradeLegacyAnswers(d), Is.False, "The migration must be idempotent.");
    }
}
