using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using com.fourth.pipeline.pos;
using com.fourth.pipeline.pos.Services.SalesApi;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class SquareSalesCsvContractTests
    {
        [TestCase(false, null)]
        [TestCase(true, null)]
        [TestCase(true, "missing")]
        [TestCase(true, "mismatch")]
        public void CreateSalesRows_GeneratesExpectedContract_ForCompletedDailyOrder(bool splitDiscount, string allocationFault)
        {
            var closedAt = "2026-04-18T09:15:00Z";

            var generator = new SquareToFourthCSVGenerator("unused")
            {
                _squareBrandSalesDataset = new SquareBrandSalesDataset
                {
                    allEmployees = new[]
                    {
                        new TeamMember
                        {
                            Id = "tm-1",
                            GivenName = "Alex",
                            FamilyName = "Cook"
                        }
                    },
                    entireCatalog = Array.Empty<CatalogObject>(),
                    allCategories = new[]
                    {
                        new CatalogObjectCategory
                        {
                            Id = "cat-1",
                            CategoryData = new CatalogCategory
                            {
                                Name = "Food"
                            }
                        }
                    },
                    allItems = new[]
                    {
                        new CatalogObjectItem
                        {
                            Id = "item-1",
                            ItemData = new CatalogItem
                            {
                                CategoryId = "stale-category",
                                ReportingCategory = new CatalogObjectCategory { Id = "cat-1" }
                            }
                        },
                        new CatalogObjectItem
                        {
                            Id = "item-2",
                            ItemData = new CatalogItem
                            {
                                CategoryId = "cat-1"
                            }
                        }
                    },
                    allProductVariations = new[]
                    {
                        new CatalogObjectItemVariation
                        {
                            Id = "var-1",
                            ItemVariationData = new CatalogItemVariation
                            {
                                ItemId = "item-1",
                                Sku = "BURGER"
                            }
                        },
                        new CatalogObjectItemVariation
                        {
                            Id = "var-2",
                            ItemVariationData = new CatalogItemVariation
                            {
                                ItemId = "item-2",
                                Sku = "FRIES"
                            }
                        }
                    },
                    allModifiers = Array.Empty<CatalogModifierList>()
                }
            };

            var order = new Order
            {
                Id = "order-1",
                LocationId = "loc-1",
                State = OrderState.Completed,
                CreatedAt = "2026-04-17T23:50:00Z",
                ClosedAt = closedAt,
                TotalMoney = Money(2800),
                TotalTaxMoney = Money(250),
                TotalDiscountMoney = Money(splitDiscount ? 275 : 200),
                LineItems = new List<OrderLineItem>
                {
                    new OrderLineItem
                    {
                        Uid = "line-1",
                        CatalogObjectId = "var-1",
                        Name = "Burger",
                        VariationName = "Regular",
                        Quantity = "2",
                        BasePriceMoney = Money(1000),
                        TotalTaxMoney = Money(190),
                        TotalMoney = Money(2090),
                        TotalDiscountMoney = Money(200),
                        Modifiers = new List<OrderLineItemModifier>
                        {
                            new OrderLineItemModifier
                            {
                                Name = "Cheese",
                                BasePriceMoney = Money(100),
                                TotalPriceMoney = Money(100)
                            }
                        },
                        AppliedDiscounts = new List<OrderLineItemAppliedDiscount>
                        {
                            new OrderLineItemAppliedDiscount
                            {
                                DiscountUid = "disc-1", AppliedMoney = allocationFault == "missing" ? null :
                                    Money(allocationFault == "mismatch" ? 199 : 200)
                            }
                        }
                    },
                    new OrderLineItem
                    {
                        Uid = "line-2",
                        CatalogObjectId = "var-2",
                        Name = "Fries",
                        VariationName = "Large",
                        Quantity = "1",
                        BasePriceMoney = Money(500),
                        TotalTaxMoney = Money(50),
                        TotalMoney = Money(550),
                        TotalDiscountMoney = Money(splitDiscount ? 75 : 0),
                        AppliedDiscounts = splitDiscount
                            ? new[] { new OrderLineItemAppliedDiscount { DiscountUid = "disc-1", AppliedMoney = Money(75) } }
                            : null
                    }
                },
                Discounts = new List<OrderLineItemDiscount>
                {
                    new OrderLineItemDiscount
                    {
                        Uid = "disc-1",
                        Name = "Lunch Promo",
                        CatalogObjectId = "discount-1",
                        AppliedMoney = Money(splitDiscount ? 275 : 200)
                    }
                },
                ServiceCharges = new List<OrderServiceCharge>
                {
                    new OrderServiceCharge
                    {
                        Uid = "svc-1",
                        Name = "Hospitality Charge",
                        CatalogObjectId = "svc-cat-1",
                        AppliedMoney = Money(50),
                        TotalMoney = Money(60),
                        TotalTaxMoney = Money(10)
                    }
                },
                Tenders = new List<Tender>
                {
                    new Tender
                    {
                        Id = "tender-1",
                        PaymentId = "payment-1",
                        AmountMoney = Money(2800),
                        CreatedAt = "2026-04-18T09:14:45Z",
                        TipMoney = Money(100),
                        Type = TenderType.Card
                    }
                }
            };

            generator._squareLocationDatasets.Add(new SquareLocationSalesDataset
            {
                TradingClock = new SquareSalesTradingClock("Europe/London"),
                Location = new Location
                {
                    Id = "loc-1",
                    Name = "Main Site"
                },
                orders = new[] { order },
                paymentsForOrders = new[]
                {
                    new Payment
                    {
                        Id = "payment-1",
                        OrderId = "order-1",
                        LocationId = "loc-1",
                        Status = "COMPLETED",
                        SourceType = "CARD",
                        TeamMemberId = "tm-1",
                        DeviceDetails = new DeviceDetails
                        {
                            DeviceId = "device-1",
                            DeviceName = "Front Till"
                        }
                    }
                },
                refundsForOrders = new[]
                {
                    new PaymentRefund
                    {
                        Id = "refund-1",
                        PaymentId = "payment-1",
                        OrderId = "order-1",
                        AmountMoney = Money(250),
                        UpdatedAt = "2026-04-18T11:00:00Z",
                        Reason = "Contract test refund",
                        Status = "COMPLETED"
                    }
                }
            });

            var destination = SquareExportTestMapping.For(generator, "UNIT-1");
            if (allocationFault != null)
            {
                var failure = Should.Throw<Exception>(() => generator.CreateSalesRows(destination).ToList()).GetBaseException();
                failure.ShouldBeOfType<InvalidOperationException>();
                failure.Message.ShouldContain(allocationFault == "missing" ? "unambiguous discount allocation" : "sales line total");
                return;
            }
            var rows = generator.CreateSalesRows(destination).ToList();

            // Every row type (items, modifiers, discounts, charges, tenders/refunds and tabs)
            // must use the confirmed Fourth codes, never Square IDs or factory defaults.
            rows.ShouldNotBeEmpty();
            rows.All(x => x.SiteLocationCode == "FOURTH-FIXTURE-SITE").ShouldBeTrue();
            rows.All(x => x.RevenueCentreCode == "004").ShouldBeTrue();
            rows.All(x => x.RevenueCentreDesc == "Fixture revenue centre").ShouldBeTrue();
            rows.All(x => x.UnitId == "UNIT-1").ShouldBeTrue();

            rows.Count(x => x.TransactionTypeCode == TransactionTypeCodes.TAB_OPEN).ShouldBe(1);
            rows.Count(x => x.TransactionTypeCode == TransactionTypeCodes.TAB_CLOSE).ShouldBe(1);
            rows.Count(x => x.TransactionTypeCode == TransactionTypeCodes.SALES_ITEM).ShouldBe(2);
            rows.Count(x => x.TransactionTypeCode == TransactionTypeCodes.MODIFIER_ITEM).ShouldBe(1);
            var discounts = rows.Where(x => x.TransactionTypeCode == TransactionTypeCodes.DISC_ITEM)
                .Select(x => x.Deduction).ToArray();
            discounts.ShouldBe(splitDiscount ? new[] { 2M, 0.75M } : new[] { 2M });
            rows.Count(x => x.TransactionTypeCode == TransactionTypeCodes.SERVICE_CHARGE).ShouldBe(2);
            rows.Count(x => x.TransactionTypeCode == TransactionTypeCodes.TENDER).ShouldBe(2);

            rows.Select(x => x.TradingDate).Distinct().ShouldBe(new[] { "2026-04-18" });

            var tenderRow = rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.TENDER && x.TenderAmount > 0);
            tenderRow.TenderAmount.ShouldBe(28.00M);
            tenderRow.Time.ShouldBe("10:14:45");
            tenderRow.TerminalCode.ShouldBe("device-1");
            tenderRow.TerminalDesc.ShouldBe("Front Till");
            var refundTenderRow = rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.TENDER && x.TenderAmount < 0);
            refundTenderRow.TenderAmount.ShouldBe(-2.50M);
            refundTenderRow.TenderTypeCode.ShouldBe("CARD_REFUND");
            refundTenderRow.TenderTypeDesc.ShouldBe("CARD REFUND");

            var serviceChargeRows = rows
                .Where(x => x.TransactionTypeCode == TransactionTypeCodes.SERVICE_CHARGE)
                .OrderBy(x => x.SalesItemDesc)
                .ToList();
            serviceChargeRows.Select(x => x.SalesItemDesc).ShouldBe(new[] { "Hospitality Charge", "Tip" });
            serviceChargeRows.Sum(x => x.TenderAmount).ShouldBe(1.60M);
            serviceChargeRows.Sum(x => x.PricePaid).ShouldBe(0M);
            serviceChargeRows.Sum(x => x.ListPrice).ShouldBe(0M);
            rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.SALES_ITEM &&
                x.SalesItemPLU == "BURGER").ListPrice.ShouldBe(10M);

            var open = rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.TAB_OPEN);
            open.TransactionStartEnd.ShouldBe(TransactionStartEndCodes.Start);
            open.Time.ShouldBe("00:50:00");
            var close = rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.TAB_CLOSE);
            close.TransactionStartEnd.ShouldBe(TransactionStartEndCodes.End);
            close.Time.ShouldBe("10:15:00");
            close.PricePaid.ShouldBe(26.40M);
            close.TenderAmount.ShouldBe(26.40M);
            close.Tax.ShouldBe(2.40M);
            close.ListPrice.ShouldBe(26.40M);

            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
                csv.WriteRecords(rows);
            var groupReport = PosGatewayGroupManifest.Read(new StringReader(writer.ToString()));
            groupReport.SiteCode.ShouldBe("FOURTH-FIXTURE-SITE");
            groupReport.TradingDate.ShouldBe(new DateOnly(2026, 4, 18));
            groupReport.RevenueCentreCodes.ShouldBe(new[] { "004" });
            groupReport.Groups.ShouldBe(new[] { new PosGatewayGroup("Food", "Food"), new PosGatewayGroup("Hospitality", "Hospitality") });
            groupReport.UnclassifiedRows.ShouldBe(0);
            var financialCheck = SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets,
                System.Text.Encoding.UTF8.GetBytes(writer.ToString()));
            // The fixture's cheese modifier has neither a code nor a verifiable allocation.
            financialCheck.Sample.Select(x => x.Code).ShouldBe(new[] { "MissingProductCode", "ChargedModifierAllocationUnverified" });
            var payload = System.Text.Encoding.UTF8.GetBytes(writer.ToString());
            var tenderCheck = SquareSalesTenderReconciliation.CheckCsv(generator._squareLocationDatasets, payload);
            tenderCheck.RefundTenders.ShouldBe(1);
            SquarePosPayloadPolicy.Review(tenderCheck, financialCheck, groupReport, payload.LongLength, destination,
                new DateOnly(2026, 4, 18), SquarePosCsvStructure.Check(payload), true).ShouldContain("RefundFormatNotApproved");
            SquarePosCsvStructure.Check(payload).ShouldBe(new[] { "MissingProductCode" });
            using var reader = new CsvHelper.CsvReader(new StringReader(writer.ToString()), CultureInfo.InvariantCulture);
            reader.Read().ShouldBeTrue();
            reader.ReadHeader();
            var day = 0M;
            var check = 0M;
            var csvDeductions = 0M;
            while (reader.Read())
            {
                reader.GetField("TradingDate").ShouldBe("2026-04-18");
                var amount = reader.GetField<decimal>("TenderAmount");
                var type = reader.GetField("TransactionTypeCode");
                if (type == TransactionTypeCodes.TAB_CLOSE)
                    check += amount;
                if (type == TransactionTypeCodes.TENDER && amount > 0)
                    day += amount;
                if (type == TransactionTypeCodes.SERVICE_CHARGE)
                    day -= amount;
                if (type == TransactionTypeCodes.DISC_ITEM)
                    csvDeductions += reader.GetField<decimal>("Deduction");
            }
            day.ShouldBe(check);
            check.ShouldBe(26.40M);
            csvDeductions.ShouldBe(splitDiscount ? 2.75M : 2M);
        }

        [Test]
        public void ResolvesSingleAssignmentButDoesNotGuessAmongMultipleOrMissingReportingCategories()
        {
            var drinks = new CatalogObjectCategory { Id = "drinks", CategoryData = new CatalogCategory { Name = "Drinks" } };
            var food = new CatalogObjectCategory { Id = "food", CategoryData = new CatalogCategory { Name = "Food" } };
            var catalog = new[] { drinks, food };
            SquareSalesCategory.Resolve(new CatalogItem { Categories = [drinks, drinks] }, catalog).ShouldBe("Drinks");
            SquareSalesCategory.Resolve(new CatalogItem { Categories = [food, drinks] }, catalog).ShouldBe(SquareSalesCategory.Unclassified);
            SquareSalesCategory.Resolve(new CatalogItem { CategoryId = "food",
                ReportingCategory = new CatalogObjectCategory { Id = "missing" } }, catalog).ShouldBe(SquareSalesCategory.Unclassified);
        }

        [TestCase("004,2026-04-18")]
        [TestCase("001,2026-04-19")]
        public void GroupReportRejectsMixedSitesOrTradingDates(string otherSiteAndDate)
        {
            using var file = new StringReader("SiteLocationCode,TradingDate,RevenueCentreCode,TransactionTypeCode,MajorGroupDesc,FamilyGroupDesc\n" +
                "001,2026-04-18,009,SALES_ITEM,Food,Bagels\n" + otherSiteAndDate + ",009,TENDER,,\n");
            Should.Throw<InvalidDataException>(() => PosGatewayGroupManifest.Read(file));
        }

        [Test]
        public void GroupReportCountsUnclassifiedProductRowsButIgnoresUnclassifiedTenders()
        {
            using var file = new StringReader("SiteLocationCode,TradingDate,RevenueCentreCode,TransactionTypeCode,MajorGroupDesc,FamilyGroupDesc\n" +
                "001,2026-04-18,009,SALES_ITEM,Unknown Category,Unknown Category\n" +
                "001,2026-04-18,009,TENDER,,\n001,2026-04-18,009,SALES_ITEM,Food,\"Bagels, filled\"\n");
            var report = PosGatewayGroupManifest.Read(file);
            report.UnclassifiedRows.ShouldBe(1);
            report.Groups.ShouldBe(new[] { new PosGatewayGroup("Food", "Bagels, filled") });
        }

        [Test]
        public void ReconciledCashTotalsDoNotOverrideRefundScopeOrClassificationHolds()
        {
            var generator = new SquareToFourthCSVGenerator("unused");
            generator._squareLocationDatasets.Add(new SquareLocationSalesDataset { Location = new Location { Id = "loc" } });
            var target = SquareExportTestMapping.For(generator, "");
            var day = new DateOnly(2026, 4, 18);
            var tenders = new SquareTenderReport(0, 0, 0, 0, 0, []);
            var details = new SquareSalesDetailReport(0, 0, []);
            var groups = new PosGatewayGroupManifest(target.SiteLocationCode, day, [target.RevenueCentreCode],
                [new PosGatewayGroup("Food", "Bagels")], 0);
            SquarePosPayloadPolicy.Review(tenders, details, groups, 1234, target, day, [], true).ShouldBeEmpty();
            SquarePosPayloadPolicy.Review(tenders, details, groups, 1234, target, day, [], false)
                .ShouldBe(new[] { "UkCurrencyScope" });
            SquarePosPayloadPolicy.Review(tenders with { RefundTenders = 1 }, details, groups, 1234, target, day, [], true)
                .ShouldBe(new[] { "RefundFormatNotApproved" });
            SquarePosPayloadPolicy.Review(tenders, details, groups with { UnclassifiedRows = 1 }, 1234, target, day, [], true)
                .ShouldBe(new[] { "GroupClassification" });
            SquarePosPayloadPolicy.Review(tenders, details, groups with { RevenueCentreCodes = ["other"] },
                    FourthPosGatewayClient.MaxCsvBytesExclusive, target, day, [], true)
                .ShouldBe(new[] { "FileSize", "PayloadScope" });
        }

        [Test]
        public void UkSalesCheckRejectsForeignLocationAndMixedSourceMoneyEvenIfCsvCurrencyWouldBePounds()
        {
            var gb = new Location { Id = "loc", Country = Country.Gb, Currency = Currency.Gbp };
            var line = new OrderLineItem { Quantity = "1", BasePriceMoney = Money(100), TotalTaxMoney = Money(20) };
            var order = new Order { LocationId = "loc", State = OrderState.Completed, LineItems = [line],
                Tenders = [new Tender { Type = TenderType.Card, PaymentId = "relevant", AmountMoney = Money(100) }] };
            var relevantPayment = new Payment { Id = "relevant", TotalMoney = Money(100) };
            var unrelatedPayment = new Payment { Id = "unrelated", TotalMoney = new Money { Amount = 3, Currency = Currency.Usd } };
            var dataset = new SquareLocationSalesDataset
            {
                Location = gb, orders = [order], paymentsForOrders = [relevantPayment, unrelatedPayment]
            };
            SquareUkSalesCurrency.IsUkPoundPayload([dataset]).ShouldBeTrue();
            dataset.Location = gb with { Country = Country.Us };
            SquareUkSalesCurrency.IsUkPoundPayload([dataset]).ShouldBeFalse();
            dataset.Location = gb with { Currency = Currency.Jpy };
            SquareUkSalesCurrency.IsUkPoundPayload([dataset]).ShouldBeFalse();
            dataset.Location = gb;

            line.TotalTaxMoney = new Money { Amount = 20, Currency = Currency.Usd };
            SquareUkSalesCurrency.IsUkPoundPayload([dataset]).ShouldBeFalse();
            line.TotalTaxMoney = Money(20);
            relevantPayment.TipMoney = new Money { Amount = 5 };
            SquareUkSalesCurrency.IsUkPoundPayload([dataset]).ShouldBeFalse();
        }

        [TestCase("same,check,09:00:02,2,SALES_ITEM,0,\n", "TransactionIdentity")]
        [TestCase("item,check,09:00:02,4,SALES_ITEM,0,\n", "CheckSequence")]
        [TestCase("item,check,09:00:02,2,SALES_ITEM,2,\n", "CheckStructure")]
        [TestCase("item,check,09:62:02,2,SALES_ITEM,0,\n", "RowTime")]
        public void RejectsBrokenStructuralEvidenceEvenWhenMoneyDidNotChange(string middle, string hold)
        {
            const string header = "TransactionId,CheckCode,Time,RecordActivityCode,TransactionTypeCode,TransactionStartEnd,TenderTypeCode\n";
            const string open = "same,check,09:00:00,1,TAB_OPEN,1,\n";
            const string close = "close,check,09:01:00,3,TAB_CLOSE,2,\n";
            var text = $"{header}{open}{middle}{close}";
            SquarePosCsvStructure.Check(System.Text.Encoding.UTF8.GetBytes(text)).ShouldContain(hold);
            SquarePosCsvStructure.Check(System.Text.Encoding.UTF8.GetBytes(header + open)).ShouldContain("CheckStructure");
        }

        [TestCase("SALES_ITEM")]
        [TestCase("DISC_ITEM")]
        [TestCase("MODIFIER_ITEM")]
        [TestCase("VOID_ITEM")]
        [TestCase("VOID_ERROR")]
        public void RequiresProductCodesEvenForZeroValueRows(string type)
        {
            const string header = "TransactionId,CheckCode,Time,RecordActivityCode,TransactionTypeCode,TransactionStartEnd,TenderTypeCode,SalesItemPLU,PricePaid\n";
            const string open = "open,check,09:00:00,1,TAB_OPEN,1,,,0\n";
            const string close = "close,check,09:01:00,3,TAB_CLOSE,2,,,0\n";
            byte[] Bytes(string code) => System.Text.Encoding.UTF8.GetBytes(
                $"{header}{open}item,check,09:00:02,2,{type},0,,{code},0\n{close}");
            SquarePosCsvStructure.Check(Bytes("0001")).ShouldBeEmpty();
            SquarePosCsvStructure.Check(Bytes(" ")).ShouldBe(new[] { "MissingProductCode" });
            SquarePosCsvStructure.Check(Bytes("")).ShouldBe(new[] { "MissingProductCode" });
        }

        [TestCase(false, 0, false)]
        [TestCase(true, 0, false)]
        [TestCase(false, 100, false)]
        [TestCase(false, 2300, false)]
        [TestCase(false, 2300, true)]
        [TestCase(true, 100, false)]
        public void ChargedModifiersSplitOnlyWhenSquareProvesTheAmounts(bool taxed, int discount, bool stacked)
        {
            var sourceTotal = (taxed ? 2301 : 2300) - discount;
            var sourceTax = taxed ? 1 : 0;
            var allocations = (stacked ? new[] { 2000, 300 } : discount == 0 ? [] : new[] { discount })
                .Select((value, i) => new OrderLineItemDiscount { Uid = $"disc-{i}", Name = "Test discount",
                    CatalogObjectId = $"discount-catalog-{i}", AppliedMoney = Money(value) }).ToArray();
            var order = new Order
            {
                Id = "order-mods", LocationId = "loc", State = OrderState.Completed,
                CreatedAt = "2026-04-18T09:10:00Z", ClosedAt = "2026-04-18T09:15:00Z",
                TotalMoney = Money(sourceTotal),
                TotalTaxMoney = Money(sourceTax),
                TotalDiscountMoney = Money(discount),
                Discounts = allocations,
                LineItems = new[]
                {
                    new OrderLineItem
                    {
                        Uid = "item", Name = "Burger", Quantity = "2", BasePriceMoney = Money(1000), CatalogObjectId = "burger-var",
                        TotalMoney = Money(sourceTotal), TotalTaxMoney = Money(sourceTax), TotalDiscountMoney = Money(discount),
                        AppliedDiscounts = allocations.Select(x => new OrderLineItemAppliedDiscount { DiscountUid = x.Uid, AppliedMoney = x.AppliedMoney }).ToArray(),
                        Modifiers = new[]
                        {
                            new OrderLineItemModifier { Name = "Extra cheese", CatalogObjectId = "mod-cheese", Quantity = "2",
                                BasePriceMoney = Money(75), TotalPriceMoney = Money(300) },
                            new OrderLineItemModifier { Name = "Sauce", CatalogObjectId = "mod-sauce", Quantity = "1",
                                BasePriceMoney = Money(0), TotalPriceMoney = Money(0) },
                            new OrderLineItemModifier { Name = "Removed topping", CatalogObjectId = "mod-remove", Quantity = "0",
                                BasePriceMoney = Money(75), TotalPriceMoney = Money(0) }
                        }
                    }
                },
                Tenders = new[] { new Tender { Id = "tender", Type = TenderType.Cash, AmountMoney = Money(sourceTotal) } }
            };
            var generator = new SquareToFourthCSVGenerator("unused")
            {
                _squareBrandSalesDataset = new SquareBrandSalesDataset
                {
                    allProductVariations = [new CatalogObjectItemVariation { Id = "burger-var",
                        ItemVariationData = new CatalogItemVariation { Sku = "BURGER" } }],
                    allItems = Array.Empty<CatalogObjectItem>(),
                    allCategories = Array.Empty<CatalogObjectCategory>()
                }
            };
            generator._squareLocationDatasets.Add(new SquareLocationSalesDataset
            {
                Location = new Location { Id = "loc" }, TradingClock = new SquareSalesTradingClock("Europe/London"),
                orders = new[] { order }, paymentsForOrders = Array.Empty<Payment>()
            });
            var rows = generator.CreateSalesRows(SquareExportTestMapping.For(generator, "UNIT")).ToList();
            var item = rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.SALES_ITEM);
            var modifiers = rows.Where(x => x.TransactionTypeCode == TransactionTypeCodes.MODIFIER_ITEM).ToList();
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture)) csv.WriteRecords(rows);
            var report = SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets,
                System.Text.Encoding.UTF8.GetBytes(writer.ToString()));

            if (!taxed && discount == 2300 && !stacked)
            {
                report.Passed.ShouldBeTrue();
                item.PricePaid.ShouldBe(0m);
                modifiers.All(x => x.PricePaid == 0 && x.Tax == 0).ShouldBeTrue();
                var deductions = rows.Where(x => x.TransactionTypeCode == TransactionTypeCodes.DISC_ITEM).ToArray();
                deductions.Select(x => (x.SalesItemPLU, x.Deduction)).ShouldBe(new[] { ("BURGER", 20m), ("mod-cheese", 3m) });
                deductions.All(x => x.DeductionCode == "discount-catalog-0" && x.DeductionDesc == "Test discount").ShouldBeTrue();
                deductions[1].DeductionCode = "different-discount";
                using var wrongDefinition = new System.IO.MemoryStream();
                SquarePosSalesPreview.WriteCsv(wrongDefinition, rows);
                SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, wrongDefinition.ToArray())
                    .Sample.Single().Code.ShouldBe("CsvCompDiscountIdentityMismatch");
                deductions[1].DeductionCode = "discount-catalog-0";
                deductions[1].SalesItemPLU = "BURGER"; // Same total, wrong item.
                using var tampered = new System.IO.MemoryStream();
                SquarePosSalesPreview.WriteCsv(tampered, rows);
                SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, tampered.ToArray())
                    .Sample.Single().Code.ShouldBe("CsvCompDiscountAttributionMismatch");
                return;
            }
            if (taxed || discount != 0)
            {
                item.PricePaid.ShouldBe(sourceTotal / 100m);
                var hold = report.Sample.Single();
                hold.Code.ShouldBe("ChargedModifierAllocationUnverified");
                hold.LineId.ShouldBe("item");
                if (taxed) hold.Explanation.ShouldContain("VAT");
                if (discount != 0) hold.Explanation.ShouldContain("discount");
                return;
            }
            report.Passed.ShouldBeTrue();
            item.PricePaid.ShouldBe(20M);
            modifiers.Count.ShouldBe(2);
            var paid = modifiers.Single(x => x.SalesItemPLU == "mod-cheese");
            paid.Qty.ShouldBe("4");
            paid.ListPrice.ShouldBe(.75M);
            paid.PricePaid.ShouldBe(3M);
            var free = modifiers.Single(x => x.SalesItemPLU == "mod-sauce");
            free.Qty.ShouldBe("2");
            free.PricePaid.ShouldBe(0M);
            var close = rows.Single(x => x.TransactionTypeCode == TransactionTypeCodes.TAB_CLOSE);
            (item.PricePaid + modifiers.Sum(x => x.PricePaid)).ShouldBe(close.PricePaid);
        }

        [TestCase("verified")]
        [TestCase("mixed")]
        [TestCase("wrong-penny")]
        [TestCase("discounted")]
        public void CamdenInclusiveVatIsSplitOnlyWhenTheOriginalLineProvesIt(string scenario)
        {
            var gross = scenario == "discounted" ? 1179 : 1180;
            var vat = scenario == "wrong-penny" ? 196 : 197;
            var taxes = new[]
            {
                new OrderLineItemTax { Uid = "vat", Type = OrderLineItemTaxType.Inclusive,
                    Scope = OrderLineItemTaxScope.LineItem, Percentage = "20.0", AppliedMoney = Money(vat) },
                new OrderLineItemTax { Uid = "other", Type = OrderLineItemTaxType.Inclusive,
                    Scope = OrderLineItemTaxScope.LineItem, Percentage = "0", AppliedMoney = Money(0) }
            };
            var applied = new OrderLineItemAppliedTax { TaxUid = "vat", AppliedMoney = Money(vat) };
            var order = new Order
            {
                Id = "order", LocationId = "loc", State = OrderState.Completed,
                CreatedAt = "2026-04-18T09:10:00Z", ClosedAt = "2026-04-18T09:15:00Z",
                Taxes = taxes, TotalMoney = Money(gross), TotalTaxMoney = Money(vat),
                Discounts = scenario == "discounted" ? [new OrderLineItemDiscount { Uid = "discount", Name = "Discount", AppliedMoney = Money(1) }] : [],
                Tenders = [new Tender { Id = "cash", Type = TenderType.Cash, AmountMoney = Money(gross) }],
                LineItems = [new OrderLineItem { Uid = "line", Name = "Pastrami", CatalogObjectId = "pastrami", Quantity = "1", BasePriceMoney = Money(820),
                    TotalMoney = Money(gross), TotalTaxMoney = Money(vat),
                    TotalDiscountMoney = Money(scenario == "discounted" ? 1 : 0),
                    AppliedDiscounts = scenario == "discounted" ? [new OrderLineItemAppliedDiscount { DiscountUid = "discount", AppliedMoney = Money(1) }] : [],
                    AppliedTaxes = scenario == "mixed" ? [applied, new OrderLineItemAppliedTax { TaxUid = "other", AppliedMoney = Money(0) }] : [applied],
                    Modifiers = new[] { ("Onion Bagel", 10), ("No Pickles", 0), ("Add Smoked Salmon", 350) }
                        .Select(x => new OrderLineItemModifier { Uid = x.Item1, Name = x.Item1, CatalogObjectId = x.Item1,
                            Quantity = "1", BasePriceMoney = Money(x.Item2), TotalPriceMoney = Money(x.Item2) }).ToArray() }]
            };
            var generator = new SquareToFourthCSVGenerator("unused")
            {
                _squareBrandSalesDataset = new SquareBrandSalesDataset
                { allProductVariations = [new CatalogObjectItemVariation { Id = "pastrami",
                    ItemVariationData = new CatalogItemVariation { Sku = "PASTRAMI" } }], allItems = [], allCategories = [] }
            };
            generator._squareLocationDatasets.Add(new SquareLocationSalesDataset
            {
                Location = new Location { Id = "loc" }, TradingClock = new SquareSalesTradingClock("Europe/London"),
                orders = [order], paymentsForOrders = []
            });
            var rows = generator.CreateSalesRows(SquareExportTestMapping.For(generator, "UNIT")).ToArray();
            var itemRows = rows.Where(x => x.TransactionTypeCode == "SALES_ITEM" || x.TransactionTypeCode == "MODIFIER_ITEM").ToArray();
            using var stream = new System.IO.MemoryStream();
            SquarePosSalesPreview.WriteCsv(stream, rows);
            var report = SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, stream.ToArray());
            if (scenario != "verified")
            {
                report.Sample.Select(x => x.Code).ShouldContain("ChargedModifierAllocationUnverified");
                return;
            }
            report.Passed.ShouldBeTrue();
            itemRows.Select(x => x.PricePaid).ShouldBe([8.20m, 0.10m, 0m, 3.50m]);
            itemRows.Select(x => x.Tax).ShouldBe([1.37m, 0.02m, 0m, 0.58m]);
            itemRows.All(x => x.TaxConv == x.Tax).ShouldBeTrue();
            itemRows.Sum(x => x.Tax).ShouldBe(1.97m);
            itemRows[0].Tax += 0.01m;
            itemRows[1].Tax -= 0.01m;
            using var wrongSplit = new System.IO.MemoryStream();
            SquarePosSalesPreview.WriteCsv(wrongSplit, rows);
            SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, wrongSplit.ToArray())
                .Sample.Select(x => x.Code).ShouldContain("CsvModifierMismatch");
        }

        [TestCase(3, 28, 23)]
        [TestCase(10, 24, 25)]
        public void TradingWindow_UsesAdjacentLondonBoundariesAcrossDst(int month, int day, int hours)
        {
            var clock = new SquareSalesTradingClock("Europe/London");
            var date = new DateOnly(2026, month, day);
            var window = clock.Window(date);
            (window.EndUtc - window.StartUtc).TotalHours.ShouldBe(hours);
            window.EndUtc.ShouldBe(clock.Window(date.AddDays(1)).StartUtc);
            clock.TradingDate(window.EndUtc.AddTicks(-1)).ShouldBe(date);
            clock.TradingDate(window.EndUtc).ShouldBe(date.AddDays(1));
            clock.LastClosedWindow(window.EndUtc).ShouldBe(window);
        }

        [Test]
        public void AttendanceSourceDays_UseLondonMidnightThroughSpringAndAutumn()
        {
            var clock = SquareSalesTradingClock.ForAttendanceSource("Europe/London");
            var spring = new DateOnly(2026, 3, 29);
            var fall = new DateOnly(2026, 10, 25);
            var march = clock.Window(spring);
            var october = clock.Window(fall);
            march.ShouldBe((new DateTime(2026, 3, 29, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 3, 29, 23, 0, 0, DateTimeKind.Utc)));
            october.ShouldBe((new DateTime(2026, 10, 24, 23, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc)));
            foreach (var day in new[] { spring, fall })
            {
                var window = clock.Window(day);
                window.EndUtc.ShouldBe(clock.Window(day.AddDays(1)).StartUtc);
                clock.LastClosedWindow(window.EndUtc.AddTicks(-1)).ShouldBe(clock.Window(day.AddDays(-1)));
                clock.LastClosedWindow(window.EndUtc).ShouldBe(window);
            }
        }

        [Test]
        public void JobAnchor_SeparatesStoreZonesAndAttendanceFromSalesCutover()
        {
            var asOf = new DateTimeOffset(2026, 6, 11, 0, 15, 0, TimeSpan.Zero);
            var londonAttendance = SquareSalesTradingClock.ForAttendanceSource("Europe/London");
            var londonSales = new SquareSalesTradingClock("Europe/London");
            var newYorkAttendance = SquareSalesTradingClock.ForAttendanceSource("America/New_York");

            londonAttendance.LastClosedWindow(asOf).ShouldBe(londonAttendance.Window(new DateOnly(2026, 6, 10)));
            londonSales.LastClosedWindow(asOf).ShouldBe(londonSales.Window(new DateOnly(2026, 6, 9)));
            newYorkAttendance.LastClosedWindow(asOf).ShouldBe(newYorkAttendance.Window(new DateOnly(2026, 6, 9)));
        }

        [Test]
        public void TradingCutover_ResolvesSkippedAndRepeatedLocalTimes()
        {
            var clock = new SquareSalesTradingClock("Europe/London", new TimeOnly(1, 30));
            var spring = new DateOnly(2026, 3, 29);
            var fall = new DateOnly(2026, 10, 25);
            clock.Window(spring).StartUtc.ShouldBe(new DateTime(2026, 3, 29, 1, 0, 0, DateTimeKind.Utc));
            clock.Window(fall).StartUtc.ShouldBe(new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc));
            clock.TradingDate(new DateTimeOffset(2026, 10, 25, 1, 15, 0, TimeSpan.Zero)).ShouldBe(fall);
        }

        [Test]
        public void CreateSalesRows_ExportsCompletedRefundOnRefundOnlyDay_WithStableId()
        {
            var generator = new SquareToFourthCSVGenerator("unused");
            var refund = new PaymentRefund
            {
                Id = "refund-old-order",
                PaymentId = "old-payment",
                OrderId = "refund-order",
                Status = "COMPLETED",
                UpdatedAt = "2026-04-18T02:30:00Z",
                AmountMoney = Money(250)
            };
            var dataset = new SquareLocationSalesDataset
            {
                Location = new Location { Id = "loc-1" },
                TradingClock = new SquareSalesTradingClock("Europe/London"),
                orders = Array.Empty<Order>(),
                paymentsForOrders = new[] { new Payment { Id = "old-payment", OrderId = "original-sale",
                    LocationId = "loc-1", Status = "COMPLETED", SourceType = "CARD" } },
                refundsForOrders = new[] { refund, refund, refund with { Id = "pending", Status = "PENDING" },
                    refund with { Id = "failed", Status = "FAILED" } }
            };
            generator._squareLocationDatasets.Add(dataset);
            var destination = SquareExportTestMapping.For(generator, "UNIT-1");

            var row = generator.CreateSalesRows(destination).Single();
            row.ReceiptCode.ShouldBe("original-sale");
            row.TradingDate.ShouldBe("2026-04-17");
            row.Time.ShouldBe("03:30:00");
            row.TenderTypeCode.ShouldBe("CARD_REFUND");
            row.TenderAmount.ShouldBe(-2.50M);
            dataset.refundsForOrders = new[] { refund with { UpdatedAt = "2026-04-19T11:00:00Z" } };
            generator.CreateSalesRows(destination).Single().TransactionId.ShouldBe(row.TransactionId);
        }

        [TestCase("conflicting-copy", "conflicting copies")]
        [TestCase("different-status-copy", "conflicting copies")]
        [TestCase("missing-amount", "positive amount or currency")]
        [TestCase("unlinked", "refund order is not the original sale")]
        [TestCase("missing-payment", "no uniquely verified original payment")]
        [TestCase("duplicate-payment", "no uniquely verified original payment")]
        [TestCase("cross-location", "another Square location")]
        [TestCase("cross-method", "Cross-method")]
        public void UnprovableRefundCannotProduceAPreviewFile(string problem, string message)
        {
            var refund = new PaymentRefund { Id = "refund", OrderId = "return-order", PaymentId = "payment",
                Status = "COMPLETED", AmountMoney = Money(250), UpdatedAt = "2026-04-18T02:30:00Z" };
            var payment = new Payment { Id = "payment", OrderId = "old-sale", LocationId = "loc",
                Status = "COMPLETED", SourceType = "CARD" };
            var generator = new SquareToFourthCSVGenerator("unused");
            generator._squareLocationDatasets.Add(new SquareLocationSalesDataset
            {
                Location = new Location { Id = "loc" },
                TradingClock = new SquareSalesTradingClock("Europe/London"),
                orders = Array.Empty<Order>(),
                refundsForOrders = problem switch
                {
                    "conflicting-copy" => new[] { refund, refund with { AmountMoney = Money(275) } },
                    "different-status-copy" => new[] { refund, refund with { Status = "REJECTED" } },
                    "unlinked" => new[] { refund with { PaymentId = null, Unlinked = true } },
                    "missing-amount" => new[] { refund with { AmountMoney = null } },
                    "cross-method" => new[] { refund with { DestinationType = "GIFT_CARD" } },
                    _ => new[] { refund }
                },
                paymentsForOrders = problem switch
                {
                    "missing-payment" => Array.Empty<Payment>(),
                    "duplicate-payment" => new[] { payment, payment with { OrderId = "other-order" } },
                    "cross-location" => new[] { payment with { LocationId = "other-location" } },
                    _ => new[] { payment }
                }
            });
            var destination = SquareExportTestMapping.For(generator, "UNIT-1");
            Should.Throw<Exception>(() => generator.CreateSalesRows(destination).ToList())
                .GetBaseException().Message.ShouldContain(message);
        }

        private static Money Money(long amount)
        {
            return new Money
            {
                Amount = amount,
                Currency = Currency.Gbp
            };
        }
    }
}
