CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

CREATE TABLE "Categories" (
    "Id" uuid NOT NULL,
    "Name" text NOT NULL,
    "Slug" text NOT NULL,
    "IsActive" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    CONSTRAINT "PK_Categories" PRIMARY KEY ("Id")
);

CREATE TABLE "Discounts" (
    "Id" uuid NOT NULL,
    "Percentage" numeric(18,2) NOT NULL,
    "StartDate" timestamp with time zone NOT NULL,
    "EndDate" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Discounts" PRIMARY KEY ("Id")
);

CREATE TABLE "Roles" (
    "Id" uuid NOT NULL,
    "Name" text NOT NULL,
    CONSTRAINT "PK_Roles" PRIMARY KEY ("Id")
);

CREATE TABLE "Tags" (
    "Id" uuid NOT NULL,
    "Name" character varying(450) NOT NULL,
    "Slug" character varying(120) NOT NULL,
    "IsActive" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    CONSTRAINT "PK_Tags" PRIMARY KEY ("Id")
);

CREATE TABLE "Products" (
    "Id" uuid NOT NULL,
    "Name" text NOT NULL,
    "Description" text NOT NULL,
    "Price" numeric(18,2) NOT NULL,
    "DiscountId" uuid,
    "IsDeleted" boolean NOT NULL,
    "Stock" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ShortDescription" text NOT NULL DEFAULT '',
    "Slug" text NOT NULL DEFAULT '',
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Products" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Products_Discounts_DiscountId" FOREIGN KEY ("DiscountId") REFERENCES "Discounts" ("Id") ON DELETE SET NULL
);

CREATE TABLE "Users" (
    "Id" uuid NOT NULL,
    "Email" text NOT NULL,
    "PasswordHash" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "RoleId" uuid NOT NULL,
    "IsEmailVerified" boolean NOT NULL,
    CONSTRAINT "PK_Users" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Users_Roles_RoleId" FOREIGN KEY ("RoleId") REFERENCES "Roles" ("Id")
);

CREATE TABLE "ProductCategories" (
    "ProductId" uuid NOT NULL,
    "CategoryId" uuid NOT NULL,
    CONSTRAINT "PK_ProductCategories" PRIMARY KEY ("ProductId", "CategoryId"),
    CONSTRAINT "FK_ProductCategories_Categories_CategoryId" FOREIGN KEY ("CategoryId") REFERENCES "Categories" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_ProductCategories_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ProductImages" (
    "Id" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "ImageUrl" text NOT NULL,
    "DisplayOrder" integer NOT NULL,
    "IsPrimary" boolean NOT NULL,
    CONSTRAINT "PK_ProductImages" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ProductImages_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ProductMetadatas" (
    "ProductId" uuid NOT NULL,
    "Publisher" text NOT NULL,
    "Developer" text NOT NULL,
    "ReleaseDate" timestamp with time zone,
    "Platform" text NOT NULL,
    CONSTRAINT "PK_ProductMetadatas" PRIMARY KEY ("ProductId"),
    CONSTRAINT "FK_ProductMetadatas_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ProductSystemRequirements" (
    "Id" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "MinimumOS" character varying(300),
    "MinimumProcessor" character varying(300),
    "MinimumMemory" character varying(100),
    "MinimumGraphics" character varying(300),
    "MinimumStorage" character varying(100),
    "MinimumNotes" character varying(500),
    "RecommendedOS" character varying(300),
    "RecommendedProcessor" character varying(300),
    "RecommendedMemory" character varying(100),
    "RecommendedGraphics" character varying(300),
    "RecommendedStorage" character varying(100),
    "RecommendedNotes" character varying(500),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ProductSystemRequirements" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ProductSystemRequirements_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ProductTags" (
    "ProductId" uuid NOT NULL,
    "TagId" uuid NOT NULL,
    CONSTRAINT "PK_ProductTags" PRIMARY KEY ("ProductId", "TagId"),
    CONSTRAINT "FK_ProductTags_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_ProductTags_Tags_TagId" FOREIGN KEY ("TagId") REFERENCES "Tags" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Carts" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "IsCheckedOut" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    CONSTRAINT "PK_Carts" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Carts_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
);

CREATE TABLE "EmailVerifications" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "CodeHash" text NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "VerifiedAt" timestamp with time zone,
    "AttemptCount" integer NOT NULL,
    "LastSentAt" timestamp with time zone,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_EmailVerifications" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_EmailVerifications_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Orders" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "Subtotal" numeric(18,2) NOT NULL,
    "Status" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "DiscountAmount" numeric(18,2) NOT NULL,
    "DiscountId" uuid,
    "FinalTotal" numeric(18,2) NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "FulfilledAt" timestamp with time zone,
    "FulfillmentEmailClaimedAt" timestamp with time zone,
    "FulfillmentEmailSentAt" timestamp with time zone,
    "FulfillmentLastError" text,
    CONSTRAINT "PK_Orders" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Orders_Discounts_DiscountId" FOREIGN KEY ("DiscountId") REFERENCES "Discounts" ("Id"),
    CONSTRAINT "FK_Orders_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id")
);

CREATE TABLE "PasswordResets" (
    "Id" uuid NOT NULL,
    "UserId" uuid,
    "Email" text NOT NULL,
    "CodeHash" text NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "VerifiedAt" timestamp with time zone,
    "ConsumedAt" timestamp with time zone,
    "AttemptCount" integer NOT NULL,
    "LastSentAt" timestamp with time zone,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    "ResetTokenHash" text,
    "ResetTokenExpiresAt" timestamp with time zone,
    CONSTRAINT "PK_PasswordResets" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_PasswordResets_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
);

CREATE TABLE "RefreshTokens" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "TokenHash" character varying(128) NOT NULL,
    "ExpiresAtUtc" timestamp with time zone NOT NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    "RevokedAtUtc" timestamp with time zone,
    "ReplacedByTokenHash" text,
    "CreatedByIp" character varying(45),
    "RevokedByIp" character varying(45),
    "UserAgent" character varying(512),
    "DeviceInfo" character varying(256),
    "ParentTokenId" uuid,
    "TokenFamilyId" uuid NOT NULL,
    "LastUsedAtUtc" timestamp with time zone,
    CONSTRAINT "PK_RefreshTokens" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RefreshTokens_RefreshTokens_ParentTokenId" FOREIGN KEY ("ParentTokenId") REFERENCES "RefreshTokens" ("Id"),
    CONSTRAINT "FK_RefreshTokens_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Reviews" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "Rating" integer NOT NULL,
    "Comment" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "IsEdited" boolean NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    CONSTRAINT "PK_Reviews" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Reviews_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id"),
    CONSTRAINT "FK_Reviews_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Wishlists" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    CONSTRAINT "PK_Wishlists" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Wishlists_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
);

CREATE TABLE "CartItems" (
    "Id" uuid NOT NULL,
    "CartId" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "Quantity" integer NOT NULL,
    CONSTRAINT "PK_CartItems" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CartItems_Carts_CartId" FOREIGN KEY ("CartId") REFERENCES "Carts" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_CartItems_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id")
);

CREATE TABLE "OrderItems" (
    "Id" uuid NOT NULL,
    "OrderId" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "UnitPrice" numeric(18,2) NOT NULL,
    "LineTotal" numeric(18,2) NOT NULL,
    "Quantity" integer NOT NULL,
    "SourceCartItemId" uuid,
    CONSTRAINT "PK_OrderItems" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_OrderItems_Orders_OrderId" FOREIGN KEY ("OrderId") REFERENCES "Orders" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_OrderItems_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id")
);

CREATE TABLE "PaymentTransactions" (
    "Id" uuid NOT NULL,
    "OrderId" uuid NOT NULL,
    "ProviderOrderCode" text NOT NULL,
    "Status" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "CheckoutUrl" text NOT NULL DEFAULT '',
    "Provider" integer NOT NULL,
    "ProviderTransactionId" text,
    "QrCodeUrl" text,
    "RawRequestPayload" text,
    "RawResponsePayload" text,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_PaymentTransactions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_PaymentTransactions_Orders_OrderId" FOREIGN KEY ("OrderId") REFERENCES "Orders" ("Id") ON DELETE CASCADE
);

CREATE TABLE "SteamKeys" (
    "Id" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "KeyValue" text NOT NULL,
    "OrderId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "InvalidatedAt" timestamp with time zone,
    "Status" integer NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    "UsedAt" timestamp with time zone,
    CONSTRAINT "PK_SteamKeys" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_SteamKeys_Orders_OrderId" FOREIGN KEY ("OrderId") REFERENCES "Orders" ("Id"),
    CONSTRAINT "FK_SteamKeys_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id")
);

CREATE TABLE "WishlistItems" (
    "Id" uuid NOT NULL,
    "WishlistId" uuid NOT NULL,
    "ProductId" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_WishlistItems" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_WishlistItems_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id"),
    CONSTRAINT "FK_WishlistItems_Wishlists_WishlistId" FOREIGN KEY ("WishlistId") REFERENCES "Wishlists" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_CartItems_CartId_ProductId" ON "CartItems" ("CartId", "ProductId");

CREATE INDEX "IX_CartItems_ProductId" ON "CartItems" ("ProductId");

CREATE UNIQUE INDEX "IX_Carts_UserId" ON "Carts" ("UserId") WHERE "IsCheckedOut" = false;

CREATE UNIQUE INDEX "IX_Categories_Slug" ON "Categories" ("Slug");

CREATE UNIQUE INDEX "IX_EmailVerifications_UserId" ON "EmailVerifications" ("UserId");

CREATE INDEX "IX_OrderItems_OrderId" ON "OrderItems" ("OrderId");

CREATE INDEX "IX_OrderItems_ProductId" ON "OrderItems" ("ProductId");

CREATE INDEX "IX_Orders_DiscountId" ON "Orders" ("DiscountId");

CREATE INDEX "IX_Orders_UserId" ON "Orders" ("UserId");

CREATE INDEX "IX_PasswordResets_Email" ON "PasswordResets" ("Email");

CREATE INDEX "IX_PasswordResets_UserId" ON "PasswordResets" ("UserId");

CREATE UNIQUE INDEX "IX_PaymentTransactions_OrderId" ON "PaymentTransactions" ("OrderId");

CREATE INDEX "IX_ProductCategories_CategoryId" ON "ProductCategories" ("CategoryId");

CREATE INDEX "IX_ProductImages_ProductId" ON "ProductImages" ("ProductId");

CREATE INDEX "IX_Products_DiscountId" ON "Products" ("DiscountId");

CREATE INDEX "IX_Products_Name" ON "Products" ("Name");

CREATE INDEX "IX_Products_Price" ON "Products" ("Price");

CREATE UNIQUE INDEX "IX_Products_Slug" ON "Products" ("Slug");

CREATE UNIQUE INDEX "IX_ProductSystemRequirements_ProductId" ON "ProductSystemRequirements" ("ProductId");

CREATE INDEX "IX_ProductTags_TagId" ON "ProductTags" ("TagId");

CREATE INDEX "IX_RefreshTokens_ParentTokenId" ON "RefreshTokens" ("ParentTokenId");

CREATE INDEX "IX_RefreshTokens_TokenFamilyId" ON "RefreshTokens" ("TokenFamilyId");

CREATE UNIQUE INDEX "IX_RefreshTokens_TokenHash" ON "RefreshTokens" ("TokenHash");

CREATE INDEX "IX_RefreshTokens_UserId" ON "RefreshTokens" ("UserId");

CREATE INDEX "IX_Reviews_ProductId" ON "Reviews" ("ProductId");

CREATE UNIQUE INDEX "IX_Reviews_UserId_ProductId" ON "Reviews" ("UserId", "ProductId");

CREATE INDEX "IX_SteamKeys_OrderId" ON "SteamKeys" ("OrderId");

CREATE INDEX "IX_SteamKeys_ProductId_Status" ON "SteamKeys" ("ProductId", "Status");

CREATE UNIQUE INDEX "IX_Tags_Name" ON "Tags" ("Name");

CREATE UNIQUE INDEX "IX_Tags_Slug" ON "Tags" ("Slug");

CREATE UNIQUE INDEX "IX_Users_Email" ON "Users" ("Email");

CREATE INDEX "IX_Users_RoleId" ON "Users" ("RoleId");

CREATE INDEX "IX_WishlistItems_ProductId" ON "WishlistItems" ("ProductId");

CREATE UNIQUE INDEX "IX_WishlistItems_WishlistId_ProductId" ON "WishlistItems" ("WishlistId", "ProductId");

CREATE UNIQUE INDEX "IX_Wishlists_UserId" ON "Wishlists" ("UserId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260513141532_InitialPostgres', '8.0.8');

COMMIT;

START TRANSACTION;


                UPDATE "Products"
                SET "Stock" = (
                    SELECT COUNT(*)
                    FROM "SteamKeys"
                    WHERE "SteamKeys"."ProductId" = "Products"."Id"
                      AND "SteamKeys"."Status" = 0
                      AND "SteamKeys"."OrderId" IS NULL
                      AND "SteamKeys"."InvalidatedAt" IS NULL
                )
            

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260515150000_SyncProductStockFromSteamKeys', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Users" ADD "DisplayName" character varying(100);


                UPDATE "Users"
                SET "DisplayName" = COALESCE(
                    SPLIT_PART("Email", '@', 1),
                    'User'
                )
                WHERE "DisplayName" IS NULL OR "DisplayName" = '';
            

ALTER TABLE "Users" ALTER COLUMN "DisplayName" SET NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260516190000_AddDisplayNameToUsers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Orders" ADD "CartId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260519_AddCartIdToOrders', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Categories" ADD "ImageUrl" character varying(500);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260520073027_AddImageUrlToCategories', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Users" ALTER COLUMN "PasswordHash" DROP NOT NULL;

ALTER TABLE "Users" ADD "AvatarUrl" text;

ALTER TABLE "Users" ADD "GoogleId" text;

CREATE INDEX "IX_Users_GoogleId" ON "Users" ("GoogleId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260522155512_AddGoogleOAuthFieldsToUsers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Users" ADD "IsSuspended" boolean NOT NULL DEFAULT FALSE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260524075122_AddIsSuspendedToUsers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Users" DROP COLUMN "AvatarUrl";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260524162129_RemoveAvatarUrlFromUsers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Users" ADD "RefreshToken" character varying(512);

ALTER TABLE "Users" ADD "RefreshTokenExpiresAt" timestamp with time zone;

CREATE INDEX "IX_Users_RefreshToken" ON "Users" ("RefreshToken");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260525070746_AddRefreshTokenFieldsToUsers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Products" ADD "IsFeatured" boolean NOT NULL DEFAULT FALSE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260528064111_AddIsFeaturedToProducts', '8.0.8');

COMMIT;

START TRANSACTION;

CREATE TABLE "Developers" (
    "Id" uuid NOT NULL,
    "Name" text NOT NULL,
    "Slug" text NOT NULL,
    "Description" text NOT NULL,
    "LogoUrl" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    CONSTRAINT "PK_Developers" PRIMARY KEY ("Id")
);

CREATE TABLE "Publishers" (
    "Id" uuid NOT NULL,
    "Name" text NOT NULL,
    "Slug" text NOT NULL,
    "Description" text NOT NULL,
    "LogoUrl" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    CONSTRAINT "PK_Publishers" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_Developers_Slug" ON "Developers" ("Slug");

CREATE UNIQUE INDEX "IX_Publishers_Slug" ON "Publishers" ("Slug");

ALTER TABLE "Products" ADD "DeveloperId" uuid;

ALTER TABLE "Products" ADD "PublisherId" uuid;

CREATE INDEX "IX_Products_DeveloperId" ON "Products" ("DeveloperId");

CREATE INDEX "IX_Products_PublisherId" ON "Products" ("PublisherId");

ALTER TABLE "Products" ADD CONSTRAINT "FK_Products_Developers_DeveloperId" FOREIGN KEY ("DeveloperId") REFERENCES "Developers" ("Id") ON DELETE SET NULL;

ALTER TABLE "Products" ADD CONSTRAINT "FK_Products_Publishers_PublisherId" FOREIGN KEY ("PublisherId") REFERENCES "Publishers" ("Id") ON DELETE SET NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260605000000_AddPublishersAndDevelopers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Developers" DROP COLUMN "WebsiteUrl";

ALTER TABLE "Publishers" DROP COLUMN "WebsiteUrl";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260605120000_RemoveWebsiteUrlFromPublishersAndDevelopers', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Developers" ADD "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW());

ALTER TABLE "Publishers" ADD "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW());

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260605130000_AddPublisherDeveloperUpdatedAtAndRelationships', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Products" DROP COLUMN "ShortDescription";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260606000000_RemoveShortDescriptionFromProducts', '8.0.8');

COMMIT;

START TRANSACTION;

ALTER TABLE "Publishers" ALTER COLUMN "LogoUrl" DROP NOT NULL;

ALTER TABLE "Publishers" ALTER COLUMN "Description" DROP NOT NULL;

ALTER TABLE "Developers" ALTER COLUMN "LogoUrl" DROP NOT NULL;

ALTER TABLE "Developers" ALTER COLUMN "Description" DROP NOT NULL;

CREATE TABLE "DataProtectionKeys" (
    "Id" integer GENERATED BY DEFAULT AS IDENTITY,
    "FriendlyName" text,
    "Xml" text,
    CONSTRAINT "PK_DataProtectionKeys" PRIMARY KEY ("Id")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260629151748_AddDataProtectionKeys', '8.0.8');

COMMIT;

START TRANSACTION;

CREATE TABLE "AiGenerationJobs" (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "OperationType" character varying(16) NOT NULL,
    "SteamAppId" integer NOT NULL,
    "ProductId" uuid,
    "ProductName" character varying(200) NOT NULL,
    "Status" character varying(32) NOT NULL,
    "Stage" character varying(32),
    "ProgressMessage" character varying(512),
    "AttemptCount" integer NOT NULL DEFAULT 0,
    "CancelRequested" boolean NOT NULL DEFAULT FALSE,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    "StartedAt" timestamp with time zone,
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
    "CompletedAt" timestamp with time zone,
    "NextAttemptAt" timestamp with time zone,
    "ExpiresAt" timestamp with time zone,
    "ErrorCode" character varying(64),
    "ErrorMessage" character varying(1024),
    "Result" jsonb,
    "EditedDraft" text,
    "ReplacementJobId" uuid,
    CONSTRAINT "PK_AiGenerationJobs" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AiGenerationJobs_AiGenerationJobs_ReplacementJobId" FOREIGN KEY ("ReplacementJobId") REFERENCES "AiGenerationJobs" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_AiGenerationJobs_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_AiGenerationJobs_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_AiGenerationJobs_ActiveUserId" ON "AiGenerationJobs" ("UserId") WHERE "Status" IN ('Queued','Processing');

CREATE INDEX "IX_AiGenerationJobs_ExpiresAt" ON "AiGenerationJobs" ("ExpiresAt");

CREATE INDEX "IX_AiGenerationJobs_NextAttemptAt" ON "AiGenerationJobs" ("NextAttemptAt");

CREATE INDEX "IX_AiGenerationJobs_ProductId" ON "AiGenerationJobs" ("ProductId");

CREATE INDEX "IX_AiGenerationJobs_Queue" ON "AiGenerationJobs" ("Status", "CreatedAt", "Id");

CREATE INDEX "IX_AiGenerationJobs_ReplacementJobId" ON "AiGenerationJobs" ("ReplacementJobId");

CREATE INDEX "IX_AiGenerationJobs_UserId_CreatedAt" ON "AiGenerationJobs" ("UserId", "CreatedAt" DESC);

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_Status_Valid"
CHECK ("Status" IN ('Queued','Processing','Completed','Failed','Cancelled'));

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_Stage_Valid"
CHECK ("Stage" IS NULL OR "Stage" IN ('FetchingData','Generating','Regenerating'));

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_Operation_Valid"
CHECK ("OperationType" IN ('Create','Edit'));

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_Active_NoExpiry"
CHECK ("Status" NOT IN ('Queued','Processing') OR "ExpiresAt" IS NULL);

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_Terminal_HasCompletedAt"
CHECK ("Status" IN ('Queued','Processing') OR "CompletedAt" IS NOT NULL);

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_Operation_Product"
CHECK ("OperationType" = 'Create' AND "ProductId" IS NULL OR "OperationType" = 'Edit');

ALTER TABLE "AiGenerationJobs"
ADD CONSTRAINT "CHK_AiGenerationJobs_AttemptCount"
CHECK ("AttemptCount" >= 0);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261115110608_AddAiGenerationJobs', '8.0.8');

COMMIT;

