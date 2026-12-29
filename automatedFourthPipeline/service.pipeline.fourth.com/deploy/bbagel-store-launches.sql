-- Supply @plan as nvarchar(max) from bbagel-store-launches.json.
-- Run inside a transaction after the StorePlannedGoLiveDate migration.
-- Only fills missing dates. A reschedule requires a separately reviewed update.
IF @@TRANCOUNT = 0 THROW 50000, 'Transaction required.', 1;

DECLARE @dates TABLE (StoreId int PRIMARY KEY, LaunchDate date NOT NULL);
INSERT @dates (StoreId, LaunchDate)
SELECT s.Id, p.LaunchDate
FROM OPENJSON(@plan) WITH (
    BrandId int '$.Brand', IntegrationId int '$.Integration',
    LocationId nvarchar(128) '$.Location', LaunchDate date '$.Date'
) p
JOIN dbo.StoreIntegrations i ON i.Id = p.IntegrationId
JOIN dbo.Stores s ON s.Id = i.StoreId AND s.BrandId = p.BrandId
JOIN dbo.Brands b ON b.Id = s.BrandId
JOIN dbo.SquareStoreConfigs c ON c.StoreIntegrationId = i.Id
    AND c.LocationId COLLATE Latin1_General_100_BIN2 = p.LocationId
WHERE b.Id = 5 AND b.Name = N'B Bagel';

IF (SELECT COUNT(*) FROM OPENJSON(@plan)) <> 8 OR (SELECT COUNT(*) FROM @dates) <> 8
    THROW 50001, 'Expected eight distinct B Bagel stores with matching Square locations.', 1;
IF EXISTS (SELECT 1 FROM dbo.Stores s JOIN @dates d ON d.StoreId=s.Id
           WHERE s.PlannedGoLiveDate <> d.LaunchDate)
    THROW 50002, 'Existing date differs from the approved plan.', 1;

UPDATE s SET PlannedGoLiveDate=d.LaunchDate
FROM dbo.Stores s JOIN @dates d ON d.StoreId=s.Id
WHERE s.BrandId=5 AND s.PlannedGoLiveDate IS NULL;
