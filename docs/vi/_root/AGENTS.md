---
source: AGENTS.md
source_sha256: 45168647b7f75631b87e04d292192174bd7d2bca929de8d0e4f8abbfa6228cd8
---

# Backend AriadnevFeed

Đọc [luật cốt lõi dùng chung](../../../.policy/core.md) và [luật backend](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/backend-architecture.md) trước khi sửa repo. Workspace sở hữu bộ luật và gói policy.

## Cấu trúc solution

- `src/` chứa các tầng .NET 10 (`Domain`, `Application`, `Infrastructure`), gói `Contracts` sinh từ protobuf, `ServiceDefaults`, host REST `Api`, host gRPC `Ingestion` và `AppHost` cho môi trường phát triển local. Giữ các tầng dùng chung độc lập với host và chia theo module.
- `tests/` chứa các project test đơn vị (`Domain.Tests`, `Application.Tests`), tích hợp (`Api.IntegrationTests`, `Ingestion.IntegrationTests`), kiến trúc (`ArchitectureTests`) và hợp đồng API (`Api.ContractTests`), cùng mã hỗ trợ test (`Support/GitHubStandIn`, `Support/PlatformContainers.cs`). Test tích hợp chạy trên PostgreSQL, Valkey và RabbitMQ thật qua Testcontainers.
- Build API để sinh lại `api/openapi/v1.json`. Làm theo quy trình hợp đồng API của workspace khi sửa API công khai.

## Các module và quyền sở hữu schema

Mọi module dùng chung một database PostgreSQL. Mỗi module sở hữu một schema riêng, giữ bảng lịch sử migration EF Core riêng (`<schema>.__ef_migrations`), và tham gia chung một transaction PostgreSQL theo phạm vi (`UnitOfWork`) trên kết nối dùng chung `ModuleConnection`.

| Module | Schema | `DbContext` | Sở hữu | Được nạp bởi |
|---|---|---|---|---|
| `Platform` | `platform` | `PlatformDbContext` | Outbox giao dịch (`outbox_messages`), inbox idempotent (`inbox_messages`), `UnitOfWork` dùng chung, `DatabaseMigrator`, nhắn tin RabbitMQ, kiểm tra health và readiness | `Api`, `Ingestion` (consumer/publisher nhắn tin nằm ở `Ingestion`) |
| `Ingestion` | `ingestion` | `IngestionDbContext` | Nguồn RSS/Atom đã duyệt (`sources`), mã băm mục đã thấy (`seen_entries`), trình tải HTTP có bộ chặn SSRF (`HttpFeedFetcher`), bộ phân tích syndication, `SourcePollingService` | `Ingestion` |
| `Feed` | `feed` | `FeedDbContext` | Mô hình đọc hướng sự kiện (`sources`, `items`), handler inbox `FeedEntryDiscoveredProcessor`, truy vấn đọc phân trang keyset (`ListFeedItems`, `GetFeedItem`) | `Api` (`AddFeedModule`), `Ingestion` (`AddFeedModule` + `AddFeedConsumer`) |
| `Identity` | `identity` | `IdentityDbContext` | Các bảng ASP.NET Core Identity, các bảng OpenIddict, khoá Data Protection (`data_protection_keys`), đăng nhập GitHub qua OpenIddict client, máy chủ OIDC, truy vấn người dùng hiện tại | `Api` (`AddApiIdentity` -> `AddIdentityModule`) |
| `Repositories` | `repositories` | `RepositoriesDbContext` | Lưu trữ cho bảng xếp hạng tăng trưởng repository: repository được theo dõi, tên cũ, `star_snapshots` phân vùng theo tháng (không có phân vùng mặc định), các lần chạy job, lần xếp hạng, dòng xếp hạng và lần công bố; client GitHub (`GitHubClient`, chỉ được `Ingestion` đăng ký qua `AddRepositoriesGitHubClient`); các command khám phá, chụp snapshot hằng ngày, bảo trì và xếp hạng cùng kho lưu và trình đọc GH Archive (`AddRepositoriesCollection`, chỉ `Ingestion`) | `Api`, `Ingestion` (`AddRepositoriesModule`) |

Giữ nguyên các ranh giới sau:
- Ghi thay đổi trạng thái của module và sự kiện outbox trong cùng một transaction (`UnitOfWork`). Consumer ghi mã lần giao vào `platform.inbox_messages` và áp dụng thay đổi dữ liệu trong cùng một transaction.
- Chỉ `PlatformDbContext` ánh xạ các bảng outbox và inbox. Mỗi `DbContext` của module chỉ ánh xạ các bảng nằm trong schema riêng của nó.
- Các yêu cầu đi ra ngoài dùng chung `src/AriadnevFeed.Infrastructure/Outbound/`: `AddressGuard` chặn địa chỉ không công khai ngay lúc kết nối và `OutboundHttp` giới hạn lượng phản hồi được đọc.
- `Feed` không đọc bảng nào trong schema `ingestion`; nó chỉ cập nhật mô hình đọc từ sự kiện `ingestion.feed-entry-discovered.v1`.

## Nơi đặt các đăng ký

- **Phương thức mở rộng DI theo module**:
  - `src/AriadnevFeed.Infrastructure/Platform/PlatformServices.cs` (`AddPlatform`, `AddPlatformMessaging`)
  - `src/AriadnevFeed.Infrastructure/Ingestion/IngestionServices.cs` (`AddIngestionModule`)
  - `src/AriadnevFeed.Infrastructure/Feed/FeedServices.cs` (`AddFeedModule`, `AddFeedConsumer`)
  - `src/AriadnevFeed.Infrastructure/Identity/IdentityServices.cs` (`AddIdentityModule`)
  - `src/AriadnevFeed.Infrastructure/Repositories/RepositoriesServices.cs` (`AddRepositoriesModule`, `AddRepositoriesGitHubClient`, `AddRepositoriesCollection`)
  - `src/AriadnevFeed.Api/Identity/IdentityServiceExtensions.cs` (`AddApiIdentity`, máy chủ/client OpenIddict, xác thực cookie và bearer, bộ kiểm tra khởi động)
- **Ghép host và ánh xạ endpoint**:
  - `src/AriadnevFeed.Api/Program.cs` gọi `AddPlatform`, `AddFeedModule`, `AddRepositoriesModule`, `AddApiIdentity`, `MapHealthEndpoints`, `MapReadinessEndpoint`, `MapIdentityEndpoints`, `MapFeedEndpoints` và `MapCurrentUserEndpoint`.
  - `src/AriadnevFeed.Ingestion/IngestionHost.cs` gọi `AddPlatform`, `AddPlatformMessaging`, `AddIngestionModule`, `AddFeedModule`, `AddRepositoriesModule`, `AddRepositoriesGitHubClient`, `AddRepositoriesCollection`, `AddFeedConsumer`, `SourcePollingService`, `RepositoryCollectionService` (khám phá, chụp số sao hằng ngày và xếp hạng), `MapHealthEndpoints`, `MapReadinessEndpoint` và dịch vụ gRPC `StatusService`.
- **Migration**: mỗi module đặt migration trong `src/AriadnevFeed.Infrastructure/<Module>/Migrations/`. `DatabaseMigrator` tự động tìm mọi `IModuleDbContext` trong `AriadnevFeed.Infrastructure` bằng reflection, chạy migration cho `platform` trước rồi đến các schema còn lại theo thứ tự chữ cái. `tools/check-migrations.sh` kiểm tra thay đổi model chưa tạo migration cho mọi context được tìm thấy.

## Thêm một context cho module

1. Tạo `<Module>DbContext : DbContext, IModuleDbContext` dưới `src/AriadnevFeed.Infrastructure/<Module>/` với `public static string Schema => "<schema>";`.
2. Trong `OnModelCreating`, gọi `modelBuilder.HasDefaultSchema(Schema)`, ánh xạ mọi bảng trong `Schema` (không bao giờ ánh xạ thực thể outbox hoặc inbox ngoài `PlatformDbContext`), và cấu hình khoá chính UUID v7 sinh ở ứng dụng với `ValueGeneratedNever()`.
3. Tạo factory cho design-time `<Module>DbContextFactory : IDesignTimeDbContextFactory<<Module>DbContext>` truyền `ModuleDbContextRegistration.CreateDesignTimeOptions<<Module>DbContext>()` vào hàm dựng của context.
4. Đăng ký context trong phương thức DI của module bằng `services.AddModuleDbContext<<Module>DbContext>()` để context gắn với `ModuleConnection` theo phạm vi và tự động tham gia transaction `UnitOfWork`.
5. Tạo migration EF Core đầu tiên với tên context tường minh:

```bash
dotnet ef migrations add Create<Module>Schema \
  --context <Module>DbContext \
  --project src/AriadnevFeed.Infrastructure \
  --output-dir <Module>/Migrations
```

6. Gắn phương thức DI của module vào `src/AriadnevFeed.Api/Program.cs` và/hoặc `src/AriadnevFeed.Ingestion/IngestionHost.cs`. `DatabaseMigrator`, `tools/check-migrations.sh` và `SchemaOwnershipTests` sẽ tự động nhận context mới.

## Chạy và xác minh

Xem [README](README.md) để khởi chạy AppHost local, dùng các endpoint `/v1` cho feed và người dùng hiện tại, dùng các endpoint đăng nhập OpenID Connect (`/v1/connect/*` và `/v1/.well-known/*`), vận hành nhắn tin, kiểm tra phụ thuộc/giấy phép và xác minh ở máy local trước khi push. Cập nhật tài liệu tiếng Anh và tiếng Việt cùng nhau.
