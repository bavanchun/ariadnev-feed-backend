---
source: README.md
source_sha256: 7ad2750c416f2748cee6bbb5315f6514a256c1f5b609434abd52faecc525771b
---

# Backend AriadnevFeed

[Bản gốc tiếng Anh](../../../README.md)

Backend chạy API REST và dịch vụ gRPC thu thập trên .NET 10. Cả hai dùng module Platform. Aspire khởi động PostgreSQL, Valkey, RabbitMQ, Grafana LGTM và hai dịch vụ ở môi trường local.

## Cài đặt

Dùng dải SDK .NET trong [global.json](../../../global.json), Docker, Aspire CLI 17.0.0, oasdiff 1.39.0, k6 2.4.0, Python 3 và công cụ hook được ghi trong bộ luật workspace. CI dùng SDK 10.0.404.

Tải và đọc script cài Aspire trước khi chạy. Từ thư mục gốc backend:

```bash
mkdir -p .local
curl --fail --silent --show-error --location https://aspire.dev/install.sh -o .local/aspire-install.sh
less .local/aspire-install.sh
(cd .local && shasum -a 256 -c ../tools/aspire-install.sha256)
bash .local/aspire-install.sh --version 17.0.0 --install-path "$PWD/.local/aspire" --skip-path
export PATH="$PWD/.local/aspire:$PATH"
lefthook install
dotnet restore --locked-mode
```

## Chạy ở máy local

Từ thư mục gốc backend, chạy AppHost:

```bash
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj
```

API lắng nghe ở `http://localhost:18081` và đồng thời mở một listener quản trị nội bộ trên loopback với cổng hiển thị ở mục endpoint `management` của API trên dashboard Aspire. Dịch vụ thu thập phục vụ gRPC ở cổng `18085` và health check HTTP ở cổng `18082`. Dashboard Aspire mở riêng, hiển thị các địa chỉ container, management và telemetry. API phục vụ Scalar ở `/v1/reference` trong môi trường Development.

Đường dẫn công khai `/v1/health` (và `/v1/alive`) là kiểm tra liveness nhẹ không chạy các probe phụ thuộc, nhờ đó các yêu cầu chưa xác thực không thể lan tỏa sang PostgreSQL, Valkey hay RabbitMQ. Kiểm tra sẵn sàng phụ thuộc chỉ đặt tại `/v1/health/ready` trên listener quản trị hoặc health nội bộ của từng dịch vụ (được cache ngắn hạn, chỉ trả về trạng thái tổng và trạng thái từng mục kiểm tra). Khi triển khai production, phải gắn listener quản trị vào mạng nội bộ và không bao giờ công khai ra bên ngoài.

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' http://localhost:18081/v1
curl --fail http://localhost:18081/v1/health
curl --fail http://localhost:<management-port>/v1/health/ready
curl --fail http://localhost:18082/v1/health/ready
k6 run load/smoke.js
```

Aspire cấp chuỗi kết nối PostgreSQL, Valkey và RabbitMQ. AppHost tạo bản sao lưu PostgreSQL trong `.local/backups/` và kiểm tra `pg_restore` đọc được bản sao lưu trước khi chạy migration. Với cơ sở dữ liệu quản lý riêng, sao lưu và kiểm tra trước rồi chạy dịch vụ thu thập với `--migrate` và cấu hình `ConnectionStrings__platform` phù hợp.

## Kiểm tra

```bash
dotnet build AriadnevFeed.slnx -warnaserror
dotnet format --verify-no-changes
DOTNET_EF=.local/ef/dotnet-ef bash tools/check-migrations.sh
dotnet test --solution AriadnevFeed.slnx
git diff --exit-code -- api/openapi/v1.json
bash tools/check-packages.sh
bash tools/check-licences.sh
```

Khi build, API sinh [hợp đồng OpenAPI 3.1](../../../api/openapi/v1.json). Bật Docker để chạy test tích hợp. Các test hợp đồng gọi oasdiff từ `PATH`. Cài `dotnet-ef` `10.0.15` một lần vào `.local/ef` (`dotnet tool install dotnet-ef --version 10.0.15 --tool-path .local/ef`) để `tools/check-migrations.sh` kiểm tra mọi `DbContext` của các module. Khi thêm migration cho một module, truyền rõ context tương ứng: `dotnet ef migrations add <Name> --context <Context> --project src/AriadnevFeed.Infrastructure`.

## Nhắn tin

Các sự kiện tích hợp dùng outbox giao dịch (`platform.outbox_messages`) và inbox lũy đẳng (`platform.inbox_messages`) qua RabbitMQ (`platform.events`, `platform.events.retry`, `platform.events.dead`).

- **Đảm bảo gửi nhận**: sự kiện được ghi vào `platform.outbox_messages` trong cùng giao dịch PostgreSQL với thay đổi trạng thái và được phát với xác nhận publisher (`mandatory: true`), đảm bảo gửi ít nhất một lần. `InboxConsumer` nhận với `BasicQos` prefetch `1` và ghi mã thông điệp vào `platform.inbox_messages` trong cùng giao dịch với bộ xử lý, giúp hiệu ứng xử lý lũy đẳng khi gửi lại. Ngữ cảnh W3C `traceparent` và `tracestate` được lưu trên bản ghi outbox, truyền qua header thông điệp và theo vết qua `AriadnevFeed.Platform.Messaging` (`send platform.events` và `process platform.events`).
- **Thử lại và tạm dừng outbox**: mỗi lần phát thất bại (ngoại lệ, broker nack, mandatory return hoặc đóng kênh) sẽ tăng `attempts`, ghi loại ngoại lệ và thông báo (cắt tối đa 500 ký tự, không bao giờ ghi payload) vào `last_error`, và đặt `next_attempt_at` theo độ trễ lũy thừa `min(2^attempts giây, 5 phút)`. Sau `10` lần thất bại, `parked_at` được gán để các bản ghi sau tiếp tục được phát.
- **Thử lại và dead-letter inbox**: thông điệp lỗi định dạng (phong bì không hợp lệ, tên sự kiện chưa biết, hoặc `JsonException`/`InvalidDataException` khi giải tuần tự) bị nack (`requeue: false`) thẳng sang `platform.events.dead` ngay lần giao đầu tiên. Các ngoại lệ khác được phát lại có xác nhận sang `platform.events.retry` (`x-message-ttl` là `30000` ms, dead-letter quay lại `platform.events`) với `x-delivery-attempt` tăng từ `1` và bỏ các header `x-death` / `x-first-death-*` của broker trước khi ack bản gốc. Khi `x-delivery-attempt` đạt `5` (năm lần giao), consumer nack với `requeue: false` sang `platform.events.dead`.
- **Phát lại bản ghi outbox bị tạm dừng**: xem `last_error`, khắc phục nguyên nhân gốc, sao lưu cơ sở dữ liệu rồi xóa `parked_at` và `attempts` để publisher xử lý lại:

```sql
UPDATE platform.outbox_messages
SET parked_at = NULL,
    attempts = 0,
    next_attempt_at = NULL,
    last_error = NULL
WHERE id = '<outbox-message-id>'
  AND published_at IS NULL
  AND parked_at IS NOT NULL;
```

- **Phát lại thông điệp trong dead-letter queue**: kiểm tra thông điệp trong `platform.events.dead`, sửa lỗi nền tảng rồi dùng RabbitMQ management UI tạo shovel đẩy thông điệp từ `platform.events.dead` trở lại `platform.events`. Tính lũy đẳng của inbox sẽ bỏ qua mọi bản trùng lặp.
- **Chỉ số đo lường** (meter `AriadnevFeed.Platform.Messaging`):
  - `ariadnevfeed.outbox.oldest_unpublished_age` (observable gauge, giây): tuổi của bản ghi outbox cũ nhất chưa phát và chưa tạm dừng.
  - `ariadnevfeed.outbox.parked` (observable gauge, số lượng): số bản ghi outbox đang tạm dừng.
  - `ariadnevfeed.outbox.publish_failures` (counter): số lần phát outbox thất bại.
  - `ariadnevfeed.inbox.retries` (counter): số lần giao được phát lại sang `platform.events.retry`.
  - `ariadnevfeed.inbox.dead_lettered` (counter): số lần giao được chuyển sang `platform.events.dead`.

## Giấy phép phụ thuộc

Phiên bản NuGet nằm trong [Directory.Packages.props](../../../Directory.Packages.props) và lock file của từng project. Các script đối chiếu gói đã restore với policy chung. Fractions đóng gói văn bản BSD-2-Clause. Script kiểm tra tệp giấy phép bằng SHA-256.

| Phụ thuộc chạy độc lập | Phiên bản | Giấy phép |
|---|---|---|
| .NET SDK | 10.0.404 trên CI | MIT |
| Aspire CLI | 17.0.0 | MIT |
| dotnet-ef | 10.0.15 | MIT |
| PostgreSQL kèm pgvector | PostgreSQL 18, pgvector 0.8.7 | PostgreSQL |
| Valkey | 9.2.0 | BSD-3-Clause |
| RabbitMQ management | 4.3.7 | MPL-2.0 |
| Grafana OTEL LGTM | 0.41.1 | Dự án image Apache-2.0, các thành phần AGPL-3.0 |
| k6 | 2.4.0 | AGPL-3.0 |
| oasdiff | 1.39.0 | Apache-2.0 |
| Spectral | 6.17.1 | Apache-2.0 |
| actions/setup-dotnet | 6.1.0 | MIT |

Các Git hook và công cụ GitHub Actions dùng chung được ghi trong [bộ luật workspace](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/dependencies-and-licences.md).
