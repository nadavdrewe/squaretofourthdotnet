# Pipeline.London Camden: combined refund replay

This is a read-only production Square check of the **4 December 2026** trading day
(04:00–04:00 Europe/London). It runs the combined sales/refunds preview twice,
compares the exact CSV bytes, verifies the nightly API snapshot checks, and
matches each void to its original Square receipt. There is no Fourth upload,
dispatch claim, seller write or SMTP path. The intake checkpoint and observations
exist only in local SQL Server temporary tables on the replay connection.

On the authorised host, use the worker's protected connection and encryption
environment in a separate process. Build the project in Release and run
`CamdenCombinedRefundProof.dll` alongside its `retail-category.json`. No tokens
or connection strings belong in the project or command line. The application
stops unless the seller, location, store binding, scopes and pinned item match.

The original Square catalogue version lacked a category. The accompanying
mapping classifies only that unassigned historic item as **QA Restock Test**.
It is not a default for other items, a production worker setting, or an edit to
the current Square catalogue. Never replace missing inventory evidence with a
test expectation.

| Receipt | Signed item total | Signed VAT | Expected Fourth line | Quantity |
| --- | ---: | ---: | --- | ---: |
| aw6w | −£1.00 | −£0.17 | VOID_ITEM | −1 |
| SkAz | −£1.00 | −£0.17 | VOID_ERROR | 0 |

Two sales, two returns, four cash tenders and four pairs of check markers:
16 rows. Both original prices were £1.00 including 17p VAT. Net cash and net VAT
are zero. The two receipts are expectations only, never inputs to the stock decision.

## Stock decision and limits

Square documents [RETURNED_BY_CUSTOMER](https://developer.squareup.com/reference/square/enums/InventoryState)
as returned but not available to sell. This is evidence of the stock state at
verification time, not a permanent flag identifying the till button. Use the
[adjustment](https://developer.squareup.com/reference/square/objects/InventoryAdjustment)
and not a change in the total stock count. The two real aw6w adjustments had
receipt timestamps in reverse order. Never use timing alone to join them.

An inferred skip requires two matching, fully paged reads of a refund-linked
SOLD → RETURNED_BY_CUSTOMER movement and at least 30 minutes since both the
refund update and the adjustment creation. A missing movement, possible
unattributed stock-in, ambiguous quantity or failed read holds the whole day.
The worker also compares the original line, return order and underlying
adjustments against the independent second preview, even if its CSV is identical.
The 30-minute wait is an integration safeguard, not a Square finality guarantee.
At most 12 pages of 1,000 adjustments are accepted per read. Exceeding the
limit results in a hold, never a partial inventory decision.

The seven-day follow-up compares the saved skip evidence for received files
with Square again and raises an alert on changes. The original pre-claim snapshot
takes precedence over any later preview. It never amends a prior file. Changes
outside the seven-day window require a separate review.
