---
source: README.md
source_sha256: 5aea6f652c8b590a18c68b0249f933363c39a1ae368ce6d905f94d3300055217
---

# Backend AriadnevFeed

[Bản gốc tiếng Anh](../../../README.md)

Backend chạy API REST và dịch vụ gRPC thu thập trên .NET 10. Cả hai dùng module Platform. Aspire khởi động PostgreSQL, Valkey, RabbitMQ, Grafana LGTM và hai dịch vụ ở môi trường local.

## Cài đặt

Dùng đúng phiên bản SDK .NET ghi trong [global.json](../../../global.json) (roll-forward bị tắt, và CI đọc cùng tệp này), Docker, Aspire CLI 17.0.0, oasdiff 1.39.0, k6 2.4.0, Python 3 và công cụ hook được ghi trong bộ luật workspace.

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

Listener quản trị của API được cấu hình bằng `ManagementPort` (cổng tùy chọn từ `1`–`65535`, mặc định không đặt và do Aspire AppHost cấp khi chạy local) và `ManagementHost` (mặc định `127.0.0.1`). Khi `ManagementPort` không được đặt, `/v1/health/ready` sẽ không được mở. Khi `ManagementPort` được đặt, API giữ nguyên các URL listener công khai từ `urls`/`ASPNETCORE_URLS`, `http_ports`, hoặc `https_ports`, và dừng khởi động ngay nếu không có cấu hình listener công khai nào trong số đó.

Các endpoint tài nguyên của API thương lượng định dạng `application/prs.hal-forms+json` (có `_templates`) và `application/hal+json` (không có `_templates`), trả về `Vary: Accept`, và tính `ETag` mạnh từ cả media type đã thương lượng lẫn nội dung đã tuần tự hóa để mỗi biểu diễn được xác thực độc lập qua `If-None-Match`. Client gửi `Accept: application/json` sẽ nhận `200 OK` với `Content-Type: application/prs.hal-forms+json` như một biểu diễn HAL-FORMS tương thích JSON.

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' http://localhost:18081/v1
curl --fail http://localhost:18081/v1/health
curl --fail http://localhost:<management-port>/v1/health/ready
curl --fail http://localhost:18082/v1/health/ready
k6 run load/smoke.js
```

Aspire cấp chuỗi kết nối PostgreSQL, Valkey và RabbitMQ. AppHost tạo bản sao lưu PostgreSQL trong `.local/backups/` và kiểm tra `pg_restore` đọc được bản sao lưu trước khi chạy migration. Với cơ sở dữ liệu quản lý riêng, sao lưu và kiểm tra trước rồi chạy dịch vụ thu thập với `--migrate` và cấu hình `ConnectionStrings__platform` phù hợp.

Để phục vụ kiểm tra sức khỏe trong container không có shell hoặc `curl`, cả `AriadnevFeed.Api` lẫn `AriadnevFeed.Ingestion` đều nhận `--health-probe <url>` làm tham số đầu tiên. Trước khi dựng host hoặc ghi log cấu hình, probe gửi một yêu cầu `GET` với thời gian chờ 3 giây và thoát với mã `0` khi nhận `200 OK`, `1` khi gặp trạng thái khác hoặc hết thời gian chờ, và `2` nếu URL không có dạng `http://localhost:<port>/...` hoặc `http://127.0.0.1:<port>/...` kèm cổng tường minh.

## Cấu hình production

Khi triển khai bằng container, các khóa cấu hình dưới đây kiểm soát việc tin cậy proxy, listener nội bộ và lọc `Host` (chỉ liệt kê tên khóa; chỉ nạp giá trị bí mật khi chạy):

- **`Hosting:TrustedProxyNetworks`**: danh sách tùy chọn các dải mạng CIDR của proxy tin cậy (ví dụ địa chỉ `/32` của reverse proxy hoặc tunnel connector). Khi có giá trị, API bật `UseForwardedHeaders` ở đầu pipeline, chỉ nhận `X-Forwarded-For` và `X-Forwarded-Proto` từ các mạng đó với `ForwardLimit` bằng `1`. Giá trị CIDR không hợp lệ sẽ làm dịch vụ dừng ngay khi khởi động; `X-Forwarded-Host` không bao giờ được tin cậy.
- **`GrpcListenAddress`**: địa chỉ IP mà `AriadnevFeed.Ingestion` lắng nghe cho gRPC (mặc định là loopback; listener health HTTP luôn giữ trên loopback). Chuỗi IP không hợp lệ sẽ làm dịch vụ dừng khi khởi động.
- **`AllowedHosts`**: bộ lọc `Host` chuẩn của ASP.NET Core; cần bao gồm tên miền công khai của API cùng với `localhost` để probe sẵn sàng truy cập được `/v1/health/ready`, trong khi các header `Host` lạ nhận mã `400`.
- **`ManagementPort`** và **`ManagementHost`**: gắn listener quản trị nội bộ của API (nơi phục vụ `/v1/health/ready`). Luôn giữ listener quản trị tách khỏi mạng công khai.
- **`SecretsDirectory`**: biến môi trường / cấu hình tùy chọn trỏ tới thư mục key-per-file (tên tệp ánh xạ `__` thành `:`). Khi được đặt trên bất kỳ host nào, nguồn key-per-file được thêm ở cuối chuỗi cấu hình để tệp secret ghi đè các nguồn trước đó; thư mục không tồn tại sẽ làm dịch vụ dừng khi khởi động.
- **`Identity:SigningCertificates`**, **`Identity:EncryptionCertificates`** và **`Identity:DataProtectionCertificates`**: danh sách có thứ tự các mục chứng chỉ PKCS#12 (`Path` hoặc `Pkcs12Base64`, kèm `Password`). Mục `0` là chứng chỉ hiện hành (`current`, bắt buộc ngoài môi trường `Development` và được kiểm tra còn hạn sử dụng khi khởi động), và mục tùy chọn `1` là chứng chỉ trước đó (`previous`) để gối đầu khi xoay vòng. Các khóa đơn lẻ cũ `Identity:SigningCertificate` và `Identity:EncryptionCertificate` vẫn được hỗ trợ làm dự phòng cho mục `0`. Data Protection mã hóa khóa mới bằng `Identity:DataProtectionCertificates:0` và chấp nhận mọi chứng chỉ Data Protection được liệt kê khi giải mã khóa cũ.
- **Thứ tự xoay chứng chỉ**:
  1. Thêm chứng chỉ mới vào vị trí `previous` (`1`) cùng với chứng chỉ hiện hành (`0`) rồi triển khai để mọi host đang chạy cùng chấp nhận cả hai.
  2. Hoán đổi chứng chỉ mới sang vị trí `current` (`0`) và giữ chứng chỉ cũ ở `previous` (`1`).
  3. Gỡ bỏ chứng chỉ cũ chỉ sau khi hết thời hạn refresh token (14 ngày) đối với chứng chỉ mã hóa, sau khi hết thời hạn ID token cộng thêm thời gian cache JWKS đối với chứng chỉ ký, và sau khi các khóa Data Protection mã hóa bằng chứng chỉ cũ đã hết hạn/xoay vòng.
- **`RateLimits:*`**: giới hạn tốc độ yêu cầu theo cửa sổ cố định, bật trong `appsettings.json` (`Enabled: true`, `WindowSeconds: 60`, `MaxBuckets: 16384` với thu hồi ưu tiên bucket hết hạn trước rồi đến bucket ít lượt truy cập nhất) và tắt trong `appsettings.Development.json` (`Enabled: false`). Các đường dẫn `/v1/health`, `/v1/alive` và `/v1/health/ready` được miễn trừ; địa chỉ IP client lấy từ header proxy tin cậy khi được cấu hình và chuẩn hóa địa chỉ IPv6 về tiền tố `/64`. Khi vượt ngưỡng, API trả về mã `429` kèm `Retry-After`, `RateLimit-Policy` và `RateLimit` (`draft-ietf-httpapi-ratelimit-headers-12`) dưới dạng RFC 9457 Problem Details cho các tuyến REST và điều hướng trình duyệt, và dưới dạng JSON OAuth `temporarily_unavailable` cho các endpoint client:
  - **Các tuyến REST** (`RestPermitLimit`: `120` mỗi `60` giây): phân tách khóa theo `sub` của bearer token hợp lệ, hoặc theo IP client nếu ẩn danh hay token không hợp lệ.
  - **Điều hướng trình duyệt** (`/v1/connect/authorize`, `/v1/connect/github/callback`, `/v1/connect/endsession`; `NavigationPermitLimit`: `20` mỗi `60` giây): phân tách khóa theo IP client.
  - **Các endpoint client** (`/v1/connect/token`, `/v1/connect/revoke`, `/v1/connect/userinfo`): các yêu cầu chưa xác thực và xác thực client hoặc bearer thất bại dùng chung giới hạn theo IP (`UnauthenticatedClientPermitLimit`: `30` mỗi `60` giây); sau khi OpenIddict xác thực thành công, các yêu cầu token/revocation dùng bucket theo `client_id` (`AuthenticatedClientPermitLimit`: `600` mỗi `60` giây) và `userinfo` dùng bucket theo `sub` (`UserInfoPermitLimit`: `120` mỗi `60` giây). **Đo đạc lại khi BFF đi vào hoạt động.**
- **Header cache cho phản hồi thử thách**: các phản hồi `401` và `403` dưới `/v1` luôn mang `Cache-Control: no-store` mà không thay đổi `Vary`.

## Ảnh container

Kho mã nguồn đi kèm [Dockerfile](../../../Dockerfile) đa tầng với hai target không chạy bằng root (`api` và `ingestion`), xây dựng trên các ảnh nền Ubuntu Noble chiseled được ghim bằng digest:

```bash
docker build --target api -t ariadnev-feed-api:local --build-arg REVISION="$(git rev-parse HEAD)" --build-arg VERSION=local .
docker build --target ingestion -t ariadnev-feed-ingestion:local --build-arg REVISION="$(git rev-parse HEAD)" --build-arg VERSION=local .
```

- **Ghim digest ảnh nền**: các tầng build và runtime ghim chính xác digest danh sách manifest MCR (`mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd` để build/publish và `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:ec3eec864c197dc642d95cb0c5439cf4c8b8b2d12a1de3d93438580f3dace63e` để chạy). Cập nhật các mã ghim này thủ công thay vì PR tự động: truy vấn digest chỉ mục OCI của MCR bằng `curl -sI -H "Accept: application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json" https://mcr.microsoft.com/v2/dotnet/<repo>/manifests/<tag>`, cập nhật [Dockerfile](../../../Dockerfile) (cùng manifest triển khai và bảng phụ thuộc của workspace), rồi kiểm chứng ở máy local.
- **Người dùng chạy và probe kiểm tra sức khỏe**: cả hai target chạy bằng người dùng không có quyền root `$APP_UID` (`1654`) và không khai báo chỉ thị `HEALTHCHECK` trong [Dockerfile](../../../Dockerfile) (Compose sẽ định nghĩa healthcheck riêng cho từng dịch vụ). Cả hai tệp thực thi đều hỗ trợ `--health-probe http://localhost:<port>/v1/health/ready`, trả về mã `0` khi gặp `200`, `1` khi không khỏe mạnh hoặc lỗi kết nối, và `2` khi URL kiểm tra không phải loopback hoặc không hợp lệ.

## Triển khai

Triển khai môi trường production và diễn tập trên máy chủ ASUS chạy qua Docker Compose với bí mật quản lý bằng `ak`, bản sao lưu PostgreSQL được kiểm chứng trước khi triển khai, chuyển đổi symlink bản phát hành nguyên tử, giám sát bằng systemd user unit và công tắc ngắt Cloudflare Tunnel tường minh; xem [tài liệu vận hành trên máy chủ ASUS](../runbooks/hosting-on-asus.md) để biết cấu trúc trên máy, quy tắc an toàn và các lệnh vòng đời.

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

Khi build, API sinh [hợp đồng OpenAPI 3.1](../../../api/openapi/v1.json). Bật Docker để chạy test tích hợp. Các test hợp đồng gọi oasdiff từ `PATH`. Cài `dotnet-ef` `10.0.16` một lần vào `.local/ef` (`dotnet tool install dotnet-ef --version 10.0.16 --tool-path .local/ef`) để `tools/check-migrations.sh` kiểm tra mọi `DbContext` của các module. Khi thêm migration cho một module, truyền rõ context tương ứng: `dotnet ef migrations add <Name> --context <Context> --project src/AriadnevFeed.Infrastructure`.

## Nhắn tin

Các sự kiện tích hợp dùng outbox giao dịch (`platform.outbox_messages`) và inbox lũy đẳng (`platform.inbox_messages`) qua RabbitMQ (`platform.events`, `platform.events.retry`, `platform.events.dead`).

- **Đảm bảo gửi nhận**: sự kiện được ghi vào `platform.outbox_messages` trong cùng giao dịch PostgreSQL với thay đổi trạng thái và được phát với xác nhận publisher (`mandatory: true`), đảm bảo gửi ít nhất một lần. `InboxConsumer` nhận với `BasicQos` prefetch `1` và ghi mã thông điệp vào `platform.inbox_messages` trong cùng giao dịch với bộ xử lý, giúp hiệu ứng xử lý lũy đẳng khi gửi lại. Ngữ cảnh W3C `traceparent` và `tracestate` được lưu trên bản ghi outbox, truyền qua header thông điệp và theo vết qua `AriadnevFeed.Platform.Messaging` (`send platform.events` và `process platform.events`).
- **Thử lại và tạm dừng outbox**: mỗi lần phát thất bại (ngoại lệ, broker nack, mandatory return hoặc đóng kênh) sẽ tăng `attempts`, ghi loại ngoại lệ và thông báo (cắt tối đa 500 ký tự, không bao giờ ghi payload) vào `last_error`, và đặt `next_attempt_at` theo độ trễ lũy thừa `min(2^attempts giây, 5 phút)`. Sau `10` lần thất bại, `parked_at` được gán để các bản ghi sau tiếp tục được phát.
- **Thử lại và dead-letter inbox**: thông điệp lỗi định dạng (phong bì không hợp lệ, tên sự kiện chưa biết, hoặc `JsonException`/`InvalidDataException` khi giải tuần tự) bị nack (`requeue: false`) thẳng sang `platform.events.dead` ngay lần giao đầu tiên. Các ngoại lệ khác được phát lại có xác nhận sang `platform.events.retry` (`x-message-ttl` là `30000` ms, dead-letter quay lại `platform.events`) với `x-delivery-attempt` tăng từ `1` và bỏ các header `x-death` / `x-first-death-*` của broker trước khi ack bản gốc. Khi `x-delivery-attempt` đạt `5` (năm lần giao), consumer nack với `requeue: false` sang `platform.events.dead`.
- **Thay đổi `Messaging:InboxRetryDelay`**: `Messaging:InboxRetryDelay` thiết lập tham số hàng đợi RabbitMQ `x-message-ttl` bất biến trên `platform.events.retry`. Việc đổi giá trị này sau khi hàng đợi đã được tạo sẽ khiến RabbitMQ từ chối khai báo với lỗi `PRECONDITION_FAILED`. Để đổi thời gian chờ thử lại, hãy xả hết thông điệp trong `platform.events.retry`, xóa hàng đợi `platform.events.retry`, rồi khởi động lại các dịch vụ để khai báo lại hàng đợi với TTL mới.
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

- **Phát lại thông điệp trong dead-letter queue**: kiểm tra thông điệp trong `platform.events.dead`, sửa lỗi nền tảng rồi dùng RabbitMQ management UI tạo shovel đẩy thông điệp từ `platform.events.dead` trở lại `platform.events`. Khi `InboxConsumer` nhận thấy lịch sử `x-death` cho biết thông điệp đã bị đưa vào hoặc phát lại từ `platform.events.dead`, bộ đếm số lần giao sẽ được đặt lại để thông điệp phát lại nhận đủ ngân sách thử lại thay vì bị dead-letter ngay ở lỗi tạm thời đầu tiên. Tính lũy đẳng của inbox sẽ bỏ qua mọi bản trùng lặp.
- **Chỉ số đo lường** (meter `AriadnevFeed.Platform.Messaging`):
  - `ariadnevfeed.outbox.oldest_unpublished_age` (observable gauge, giây): tuổi của bản ghi outbox cũ nhất chưa phát và chưa tạm dừng.
  - `ariadnevfeed.outbox.parked` (observable gauge, số lượng): số bản ghi outbox đang tạm dừng.
  - `ariadnevfeed.outbox.publish_failures` (counter): số lần phát outbox thất bại.
  - `ariadnevfeed.inbox.retries` (counter): số lần giao được phát lại sang `platform.events.retry`.
  - `ariadnevfeed.inbox.dead_lettered` (counter): số lần giao được chuyển sang `platform.events.dead`.

## Nguồn tin

Dịch vụ thu thập định kỳ lấy dữ liệu từ các nguồn RSS 2.0 và Atom 1.0 đã được phê duyệt trong `Ingestion:Sources` của tệp `src/AriadnevFeed.Ingestion/appsettings.json`, đồng thời ghi các mục mới phát hiện vào `ingestion.seen_entries` và `platform.outbox_messages` (`ingestion.feed-entry-discovered.v1`) trong cùng một giao dịch. Module `Feed` tiêu thụ `ingestion.feed-entry-discovered.v1` qua inbox và lưu các mục tin lũy đẳng vào `feed.items` và `feed.sources`.

### Nguồn đang hoạt động

Ghi công nguồn được thể hiện bằng tên nguồn kèm đường dẫn tới trang bài viết gốc. Nếu nguồn gốc xóa và đăng lại một bài viết với GUID mới, bài đó sẽ xuất hiện như một mục tin mới.

| Nguồn | Khóa | URL nguồn tin | Giấy phép | Điều khoản | Ngày duyệt | Người duyệt |
|---|---|---|---|---|---|---|
| web.dev Blog | `web-dev-blog` | `https://web.dev/static/blog/feed.xml` | `CC-BY-4.0` | [Google Developers Site Policies](https://developers.google.com/site-policies) | 2026-11-23 | Trưởng dự án theo ủy quyền của chủ sở hữu |

- **Yêu cầu ghi nhận phê duyệt**: mỗi mục trong `Ingestion:Sources` phải khai báo `key` (chuỗi kebab-case chữ thường duy nhất), `name`, `feedUrl`, `siteUrl`, `language` (`vi` hoặc `en`), `pollIntervalMinutes` (15 đến 1440), `approvedOn` (`YYYY-MM-DD`), `licence` (mã SPDX, hoặc `terms` khi quyền sử dụng dựa trên điều khoản bằng văn bản của trang), và `termsUrl`. Các trường tùy chọn: `enabled` (mặc định `true`), `excerptPermitted` (mặc định `true`), và `excerptMaxLength` (mặc định `500`). Kiểm tra cấu hình khi khởi động sẽ từ chối mọi nguồn thiếu `approvedOn`, `licence`, hoặc `termsUrl`.
- **Dừng một nguồn**: đặt `enabled` thành `false` hoặc xóa nguồn khỏi cấu hình để ngừng lấy dữ liệu mà không xóa lịch sử nguồn hay các mục đã ghi nhận.
- **Lấy dữ liệu lịch sự và giới hạn**: các yêu cầu gửi `User-Agent: AriadnevFeed/<version> (+https://feed.ariadnev.com)` cùng `If-None-Match` và `If-Modified-Since` từ bộ xác thực đã lưu, áp dụng giới hạn kết nối 5 giây và tổng thời gian 20 giây, theo tối đa 3 chuyển hướng `http`/`https`, và giới hạn kích thước phản hồi 2 MiB tính trên dữ liệu đã giải nén. Với nguồn đăng nhiều bài ở lần lấy đầu tiên, mỗi mục hợp lệ tạo một sự kiện nhỏ trong khi các mục không hợp lệ bị bỏ qua và đếm lại; bộ phát outbox xử lý theo nhịp riêng. Khi lỗi, lịch thử lại áp dụng độ trễ lũy thừa `min(interval * 2^failures, 6 giờ)`.
- **Bộ bảo vệ địa chỉ**: bộ tải nguồn tin kết nối trực tiếp (`UseProxy = false`) và bỏ qua các biến môi trường proxy (`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`) để lưu lượng đi ra không bao giờ bỏ qua bước kiểm tra địa chỉ. Callback kết nối HTTP phân giải tên miền đích và từ chối mọi địa chỉ loopback, nội bộ (private), link-local, unique-local và dải dành riêng IPv4/IPv6 ở cả yêu cầu ban đầu lẫn mọi bước chuyển hướng. `Ingestion:AllowPrivateAddresses` mặc định là `false` và làm khởi động thất bại nếu bật `true` ngoài môi trường `Development`.
- **Chỉ số đo lường** (meter `AriadnevFeed.Ingestion`) và **theo vết** (activity source `AriadnevFeed.Ingestion`, span `poll feed source`):
  - `ariadnevfeed.ingestion.fetches` (counter, thẻ `outcome`: `updated`, `not_modified`, `failed`).
  - `ariadnevfeed.ingestion.entries_discovered` (counter): số mục mới hoặc đã thay đổi được đưa vào outbox.
  - `ariadnevfeed.ingestion.entries_skipped` (counter): số mục không hợp lệ bị bỏ qua khi phân tích.
- **Chỉ số mô hình đọc tin** (meter `AriadnevFeed.Feed`). Mỗi bộ đếm chỉ tăng sau khi giao dịch inbox áp dụng sự kiện đã commit, nên một lần giao bị hoàn tác cùng các lần thử lại của nó không được tính:
  - `ariadnevfeed.feed.items_created` (counter): số mục tin mới được lưu vào `feed.items`.
  - `ariadnevfeed.feed.items_revised` (counter): số mục tin hiện có được cập nhật từ phiên bản mới hơn có thay đổi.
  - `ariadnevfeed.feed.revisions_ignored` (counter): số phiên bản cũ hơn hoặc không thay đổi bị bỏ qua.
- **Chỉ số của client GitHub** (meter `AriadnevFeed.Repositories`):
  - `ariadnevfeed.repositories.github.requests` (counter, tag `api` = `graphql`/`search` và `outcome` = `ok`/`rate_limited`/`failed`).
  - `ariadnevfeed.repositories.github.points_remaining` (gauge): số điểm GraphQL còn lại trong cửa sổ một giờ.
  - `ariadnevfeed.repositories.github.token_expires_in_days` (gauge): chỉ ghi nhận khi GitHub gửi header hạn của token.
- **Metric thu thập repository** (cùng meter):
  - `ariadnevfeed.repositories.candidates` (counter, tag `source` = `search`/`archive`, `outcome` = `admitted`/`resumed`/`displaced`/`skipped`, và `reason` khi bị bỏ qua).
  - `ariadnevfeed.repositories.tracked` (gauge, tag `state`), `ariadnevfeed.repositories.snapshots_written` (counter), `ariadnevfeed.repositories.sweep_coverage` (gauge, từ 0 đến 1), `ariadnevfeed.repositories.sweep_duration` (histogram, giây) và `ariadnevfeed.repositories.partition_failures` (counter).
  - `ariadnevfeed.repositories.rankings_published` và `ariadnevfeed.repositories.ranking_eligible` (counter và gauge, tag `period` = `day`/`week`/`month`), `ariadnevfeed.repositories.last_publication_age` (gauge, số giây từ lần công bố bảng xếp hạng gần nhất) và `ariadnevfeed.repositories.rankings_late` (counter).
- **Metric của luồng xếp hạng** (cùng meter, host API): `ariadnevfeed.repositories.live.connections` (up-down counter, số luồng đang mở), `ariadnevfeed.repositories.live.connections_rejected` (counter, số luồng bị từ chối khi đạt giới hạn), `ariadnevfeed.repositories.live.events_sent` (counter, kể cả sự kiện phát lại) và `ariadnevfeed.repositories.live.watch_failures` (counter, số lần kiểm tra công bố mới bị lỗi).

## Truy cập GitHub API

Host Ingestion đọc các repository công khai qua GraphQL API và Search API của GitHub. Host gửi mỗi lần một yêu cầu, tạm dừng khi số điểm GraphQL còn lại sẽ xuống dưới `Repositories:GitHub:PointReserve` (mặc định 500), chờ hết các giới hạn phụ, kết nối qua `AddressGuard`, không theo chuyển hướng và đọc tối đa 5 MiB mỗi phản hồi. `Repositories:Collection:Enabled` mặc định tắt; Compose và AppHost bật giá trị này, và khi đó host từ chối khởi động nếu thiếu token. Ngoài môi trường `Development`, địa chỉ API chỉ được là `https://api.github.com/`. `Repositories:ExcludedRepositories` liệt kê các mục `owner/name` không bao giờ được theo dõi ([Thu thập repository](#thu-thập-repository)).

Token là fine-grained personal access token chỉ có quyền đọc repository công khai và có ngày hết hạn, mang tên `GITHUB_API_TOKEN`. Chỉ host Ingestion nhận token. Với `--github-stand-in`, AppHost tự tạo một giá trị phát triển và trỏ Ingestion vào stand-in nên không cần token thật. Khi không dùng stand-in, hãy export âm thầm trước khi khởi chạy Aspire:

```bash
IFS= read -r -s GITHUB_API_TOKEN && export GITHUB_API_TOKEN
```

Để xoay vòng, tạo token mới trên GitHub, lưu vào đúng tham chiếu vault cũ, triển khai lại, xác nhận `ariadnevfeed.repositories.github.requests` có đếm kết quả `ok`, rồi thu hồi token cũ. [Runbook vận hành](../runbooks/hosting-on-asus.md#xoay-vòng-theo-từng-loại-bí-mật) ghi các bước cho môi trường triển khai.

## Thu thập repository

Khi bật `Repositories:Collection:Enabled`, host Ingestion chạy lần lượt các job dưới đây, mỗi phút kiểm tra một lần. Ngày tính theo UTC. Mỗi lần chạy được giữ chỗ bằng một dòng trong `repositories.job_runs`, nên instance thứ hai không chạy lại; lần chạy thất bại hoặc chưa xong được thử lại sau 15 phút, và lần chạy mà host ngừng báo tin được host khác nhận sau hai giờ.

1. Tạo các phân vùng `star_snapshots` cho tháng này và hai tháng tiếp theo.
2. Tìm trên GitHub các repository tạo trong 30 ngày qua có ít nhất 50 sao, và có push trong 7 ngày qua với ít nhất 500 sao (`Repositories:Discovery`). Repository fork, đã lưu trữ, bị vô hiệu hóa, mirror hoặc nằm trong danh sách loại trừ không bao giờ được theo dõi, và nhiều nhất `Repositories:Discovery:Cap` (50.000) repository ở trạng thái hoạt động.
3. Khi bật `Repositories:Archive:Enabled`, từ 01:00, đếm sự kiện watch của ngày hôm trước trong [GH Archive](https://www.gharchive.org/) và nhận các repository có ít nhất 5 sự kiện và 50 sao.
4. Lưu một số sao và số fork cho mỗi repository đang hoạt động.
5. Áp dụng danh sách loại trừ, tạm dừng repository tăng chưa tới 10 sao trong 30 ngày sau 60 ngày theo dõi (`Repositories:Eviction`), xóa snapshot của repository đã biến mất 30 ngày, và chỉ giữ ngày thứ Hai trong các tháng cũ hơn 13 tháng. Một vị trí trong top 1.000 chỉ giữ repository khỏi bị tạm dừng hoặc bị thay thế khi vị trí đó nằm trong 30 ngày gần nhất.
6. Xếp hạng mức tăng sao trong 1, 7 và 30 ngày gần nhất, lưu 1.000 vị trí đầu của mỗi kỳ và ghi một lần công bố cho ngày đó. Một kỳ chỉ được công bố khi ngày bắt đầu của kỳ có số sao, nên bảng xếp hạng tháng xuất hiện sau 30 ngày. Job chờ đến khi 99% repository đang hoạt động có số sao của hôm nay, thử lại sau mỗi 15 phút; từ 06:00 job công bố phần đã thu thập được và đếm là công bố trễ.

Một repository đang tạm dừng được thu thập trở lại khi tìm kiếm hoặc GH Archive thấy nó có nhiều hơn số sao đọc lần cuối trước khi tạm dừng ít nhất `Repositories:Eviction:PauseBelowGain` (10) sao. Nó chiếm một chỗ dưới giới hạn như một ứng viên mới và giữ nguyên lịch sử.

Một mục trong `Repositories:ExcludedRepositories` khớp với tên hiện tại của repository, và với repository đã được theo dõi thì khớp cả tên cũ. Lần đầu một tên trong danh sách trở thành ứng viên, repository được lưu với trạng thái `excluded`, nên việc loại trừ vẫn giữ sau khi đổi tên; nó không chiếm chỗ dưới giới hạn. Xóa mục khỏi danh sách không gỡ trạng thái loại trừ. Muốn khôi phục repository đó, hãy sao lưu cơ sở dữ liệu rồi tự sửa `state` của nó trong `repositories.repositories`.

Compose bật cả việc thu thập lẫn GH Archive; đặt `Repositories__Archive__Enabled=false` để chỉ ngừng đọc GH Archive, hoặc `Repositories__Collection__Enabled=false` để dừng cả sáu job.

## Đăng nhập

API vận hành nhà cung cấp OpenID Connect dưới `/v1/` bằng OpenIddict và ASP.NET Core Identity (discovery tại `/v1/.well-known/openid-configuration`, JWKS tại `/v1/.well-known/jwks`, các endpoint tại `/v1/connect/{authorize,token,userinfo,revoke,endsession}` và `/v1/connect/github/callback`). Cookie đăng nhập cục bộ (`__Host-ariadnev-signin`) có thuộc tính `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`, chỉ tồn tại theo phiên với thời hạn tuyệt đối 30 phút.

- **Quy tắc trình duyệt ở máy local**: cookie có tiền tố `__Host-` yêu cầu `Secure`. Chromium và Firefox chấp nhận cookie `Secure` trên `http://localhost`; Safari thì không. Hãy dùng Chromium hoặc Firefox khi đăng nhập ở máy local.
- **Không bao giờ dùng thông tin xác thực production với AppHost ở máy local**: các môi trường đã triển khai và môi trường production dùng thông tin OAuth và client riêng biệt, không bao giờ được nhập trên máy phát triển. Chỉ dùng thông tin xác thực cục bộ hoặc dành cho môi trường phát triển khi chạy AppHost.
- **Cung cấp thông tin xác thực qua biến môi trường xuất trong shell**: `SecretParameterAliases` ánh xạ các biến môi trường POSIX sang các tham số của AppHost (`Parameters:web-client-secret` từ `Parameters__web_client_secret` hoặc `ARIADNEV_WEB_CLIENT_SECRET`, `Parameters:github-client-id` từ `Parameters__github_client_id` hoặc `GITHUB_OAUTH_CLIENT_ID`, `Parameters:github-client-secret` từ `Parameters__github_client_secret` hoặc `GITHUB_OAUTH_CLIENT_SECRET`, và `Parameters:github-api-token` từ `Parameters__github_api_token` hoặc `GITHUB_API_TOKEN`) khi cấu hình `Parameters:*` tương ứng chưa được đặt. Hãy xuất âm thầm các biến cần thiết trong shell tương tác của chính bạn trước khi khởi chạy Aspire. **Không bao giờ nhập giá trị bí mật vào hộp thoại nhập tham số trên dashboard Aspire**, vì hộp thoại dashboard sẽ lưu giá trị đã nhập xuống ổ đĩa.
- **Đăng nhập phát triển (máy chủ giả lập GitHub)**: khởi động máy chủ giả lập GitHub cục bộ (chỉ dùng trong môi trường Development; API từ chối khởi động ngoài Development nếu có bất kỳ cấu hình ghi đè `Identity:GitHub:{AuthorizationEndpoint,TokenEndpoint,UserInformationEndpoint}` nào) và đăng nhập một thành viên phát triển cố định mà không cần GitHub OAuth App. Xuất âm thầm `ARIADNEV_WEB_CLIENT_SECRET` (hoặc `Parameters__web_client_secret`) trong shell tương tác và truyền `-- --github-stand-in` sẽ khởi chạy AppHost mà không hiện hộp thoại nhập tham số trên dashboard và không ghi khóa `Parameters:web-client-secret` dưới `~/.aspire/secrets/`:

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in
```

- **Nạp dữ liệu feed cho môi trường phát triển (`--seed-feed`)**: tùy chọn chỉ dùng trong môi trường Development (bắt buộc đi kèm `--github-stand-in`; cả hai tùy chọn đều bị từ chối ngoài `Development`) giúp máy chủ giả lập phục vụ một nguồn RSS 2.0 mẫu gồm 30 mục tin tại `/feeds/development.xml` và đấu nối vào `AriadnevFeed.Ingestion` (`Ingestion:AllowPrivateAddresses=true`, nguồn `stand-in-development-feed`), nhờ đó `GET /v1/feed/items` trải qua ít nhất hai trang ở mức `limit=20` mặc định kèm con trỏ `_links.next`:

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in --seed-feed
```

- **Lịch sử repository cho môi trường phát triển (`--seed-repositories`)**: tùy chọn chỉ dùng trong môi trường Development (bắt buộc đi kèm `--github-stand-in`; bị từ chối ngoài `Development`, và chỉ được biên dịch vào bản build Debug), theo dõi các repository của máy chủ giả lập và ghi 40 ngày số sao giả lập cho chúng, rồi lượt quét hôm nay nối tiếp. Sau đó các dòng job trong `repositories.job_runs` kết thúc với `succeeded`. Khi tùy chọn này đang bật, `POST /development/repositories/next-day` trên listener health của Ingestion (cổng 18082) thêm một ngày số sao nữa và công bố bảng xếp hạng của ngày đó.

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in --seed-repositories
```

- **Đăng nhập quản trị cho môi trường phát triển (`--dev-admin`)**: tùy chọn chỉ dùng trong môi trường Development (bắt buộc đi kèm `--github-stand-in`; bị từ chối ngoài `Development`) để thử và kiểm tra các màn hình quản trị ở máy local. Khi đó trang authorize của máy chủ giả lập hỏi tài khoản nào đăng nhập, `Development member` (GitHub id 900001, login `ariadnev-dev`) hay `Development admin` (900002, `ariadnev-dev-admin`), và API gán vai trò `admin` cho tài khoản quản trị lúc đăng nhập, nên `GET /v1/me` trả `"roles": ["admin"]` cho tài khoản đó. AppHost truyền `Identity__DevelopmentAdminGitHubIds__0` cho API. Mã gán vai trò chỉ được biên dịch vào bản build Debug (image container là bản build Release), chỉ chạy trong `Development`, và chỉ khi endpoint người dùng của máy chủ giả lập được cấu hình; API từ chối khởi động khi `Identity:DevelopmentAdminGitHubIds` được đặt trong bản build Release, ngoài `Development`, hoặc khi không có máy chủ giả lập, và ghi một cảnh báo cho mỗi lần gán vai trò. Vai trò còn lại trong cơ sở dữ liệu local cho tới khi cơ sở dữ liệu được đặt lại.

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj -- --github-stand-in --seed-feed --dev-admin
```

- **Đăng nhập GitHub thật (GitHub OAuth App phát triển cục bộ)**: xuất âm thầm `ARIADNEV_WEB_CLIENT_SECRET`, `GITHUB_OAUTH_CLIENT_ID`, `GITHUB_OAUTH_CLIENT_SECRET`, và `GITHUB_API_TOKEN` (hoặc các bí danh POSIX `Parameters__*` do `SecretParameterAliases` ánh xạ) trong shell tương tác, sau đó khởi chạy AppHost:

```bash
IFS= read -r -s ARIADNEV_WEB_CLIENT_SECRET && export ARIADNEV_WEB_CLIENT_SECRET
IFS= read -r -s GITHUB_OAUTH_CLIENT_ID && export GITHUB_OAUTH_CLIENT_ID
IFS= read -r -s GITHUB_OAUTH_CLIENT_SECRET && export GITHUB_OAUTH_CLIENT_SECRET
IFS= read -r -s GITHUB_API_TOKEN && export GITHUB_API_TOKEN
aspire run --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj
```

- **Dữ liệu lưu trên ổ đĩa cục bộ và dọn dẹp**: Aspire giữ bản sao dạng văn bản rõ trên ổ đĩa ở hai vị trí:
  - `~/.aspire/secrets/apphost-*/` lưu mọi giá trị tham số được nhập qua hộp thoại dashboard Aspire.
  - `~/.aspire/dashboard/runs/*/dashboard.db` lưu các biến môi trường không che của mọi tài nguyên.
  - Sau mọi lần chạy local có dùng thông tin xác thực thật, hãy dừng AppHost trước, rồi chỉ xóa các thư mục chạy dưới `~/.aspire/dashboard/runs/` có chứa tệp đánh dấu `AriadnevFeed-*` và mọi thư mục `~/.aspire/secrets/apphost-*/` có chứa các khóa `Parameters:*` của AppHost này (không in ra giá trị), tránh ảnh hưởng tới các dự án Aspire khác:

```bash
aspire stop --apphost src/AriadnevFeed.AppHost/AriadnevFeed.AppHost.csproj
python3 -c '
import json, pathlib, shutil
home = pathlib.Path.home()
for marker in (home / ".aspire/dashboard/runs").glob("*/AriadnevFeed-*"):
    shutil.rmtree(marker.parent, ignore_errors=True)
keys = {"Parameters:web-client-secret", "Parameters:github-client-id", "Parameters:github-client-secret", "Parameters:github-api-token"}
for folder in (home / ".aspire/secrets").glob("apphost-*"):
    for f in folder.glob("*.json"):
        try:
            data = json.loads(f.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if isinstance(data, dict) and keys.intersection(data):
            shutil.rmtree(folder, ignore_errors=True)
            break
'
```

- **Xác thực client bằng HTTP `Basic` (`client_secret_basic`)**: theo RFC 6749 mục 2.3.1, các client xác thực tới `/v1/connect/token` hoặc `/v1/connect/revoke` bằng HTTP `Basic` phải mã hóa phần trăm (percent-encode) cả `client_id` lẫn `client_secret` (ví dụ: `+` thành `%2B` và `%` thành `%25`) trước khi nối với dấu `:` và mã hóa Base64.

## API

Mọi endpoint REST công khai đều đặt dưới `/v1`, tuân thủ thương lượng nội dung qua `Accept` giữa `application/prs.hal-forms+json` (ưu tiên) và `application/hal+json` (trả về `406` Problem Details khi loại nội dung không được hỗ trợ và luôn gửi `Vary: Accept`), đồng thời dùng RFC 9457 `application/problem+json` cho các phản hồi lỗi. Quá trình build sẽ sinh lại [hợp đồng OpenAPI 3.1](../../../api/openapi/v1.json).

| Đường dẫn | Xác thực | Mô tả |
|---|---|---|
| `GET /v1` | không | Tài nguyên gốc cung cấp `_links.self`, `_links.feedItems` dạng template, `_links.me`, `_links.openidConfiguration`, `_links.rankings` và `_links.repositories` dạng template, cùng `_links.liveUpdates` (`type: text/event-stream`). |
| `GET /v1/feed/items` | không | Danh sách mục tin phân trang (`cursor`, `limit` 1–50, mặc định 20), sắp xếp mới nhất trước theo `listedAt` rồi đến `id`, kèm `_embedded.items` và `_links.next` khi còn trang kế. |
| `GET /v1/feed/items/{id}` | không | Chi tiết một mục tin kèm `_embedded.source` (`_links.site` tới trang nguồn) và `_links.original` (`text/html`) tới bài viết gốc. |
| `GET /v1/rankings/{period}` | không | Bảng xếp hạng mới nhất đã công bố cho `day`, `week` hoặc `month` theo số sao tăng ròng (`cursor`, `limit` 1–100, mặc định 50; chỉ đọc được 100 vị trí đầu), kèm `languages`, `_embedded.entries` (mỗi mục có `_embedded.repository`) và `_links.next` khi còn trang kế. Trả về `404` với problem type `https://feed.ariadnev.com/problems/ranking-not-published` cho tới khi kỳ đó được công bố lần đầu. |
| `GET /v1/rankings/events` | không | Server-sent events (`text/event-stream`, `Cache-Control: no-store`) báo mỗi lần công bố bảng xếp hạng: đầu tiên là `retry: 10000`, sau đó là các sự kiện có `id` là ngày as-of, `event: rankings-published` và `data` dạng JSON (`asOf`, `periods`, `publishedAt`). Khi không có gì để phát lại, frame mở đầu còn mang `id:` là ngày công bố mới nhất, nên client chưa từng nhận sự kiện nào vẫn kết nối lại với `Last-Event-ID`. Cứ 20 giây có một comment `: keep-alive`, và luồng kết thúc sau 15 phút trừ đi một phần ngẫu nhiên tối đa một phần mười (không bao giờ ngắn hơn một chu kỳ heartbeat), để các luồng mở cùng lúc không kết thúc cùng lúc. `Last-Event-ID` phát lại các lần công bố bị lỡ từ đó, tối đa 7 lần gần nhất; giá trị không phải ngày bị bỏ qua. Các luồng đọc những lần công bố mới nhất từ bộ nhớ và không giữ kết nối cơ sở dữ liệu nào. `Accept` phải chấp nhận `text/event-stream` (nếu không thì `406`). Mỗi instance giữ tối đa 1.000 luồng và trả về `503` kèm `Retry-After: 30` khi vượt mức đó. Instance cũng trả về `503` kèm `Retry-After: 30` khi không đọc được các lần công bố: một luồng mới chờ chúng tối đa một chu kỳ kiểm tra (không quá 10 giây). Mỗi instance đọc các lần công bố mới nhất một lần khi khởi động và sau đó mỗi 15 giây. `Repositories:Live` đặt `PollInterval`, `HeartbeatInterval` (tối đa 100 giây), `MaxLifetime` và `MaxConnections`. |
| `GET /v1/repositories/{owner}/{name}` | không | Một repository đang theo dõi kèm số sao tăng, `trend` 90 ngày, `weeklyRank`, `weeklyRankHistory` và `dailyNetChange` 30 ngày, cùng tối đa bốn repository liên quan trong `_embedded.related`. Tên cũ trả về tên hiện tại trong `_links.self`; repository không có, đã mất (`gone`) hoặc bị loại trừ trả về `404`, còn owner hoặc name sai định dạng trả về `400`, báo lỗi dưới `errors.owner` hoặc `errors.name`. |
| `GET /v1/repositories/{owner}/{name}/star-history` | không | Tối đa 366 ngày số sao đã lưu, cửa sổ mới nhất trước (`cursor`), kèm `_links.previous` tới cửa sổ cũ hơn khi còn. |
| `GET /v1/me` | `Bearer` token (scope `api`) | Hồ sơ người dùng hiện tại đã xác thực (`id`, `displayName`, `githubLogin`, `avatarUrl`, `roles`, `_links.self`). `roles` liệt kê tên các vai trò tài khoản đang giữ theo thứ tự ordinal và rỗng với thành viên không có vai trò nào; hiện chưa có gì ở production gán vai trò. |

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1'
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1/feed/items?limit=5'
curl --fail -H 'Accept: application/hal+json' 'http://localhost:18081/v1/feed/items/<item-id>'
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1/rankings/week?limit=100'
curl --fail -H 'Accept: application/prs.hal-forms+json' 'http://localhost:18081/v1/repositories/<owner>/<name>'
curl --fail -N -H 'Accept: text/event-stream' 'http://localhost:18081/v1/rankings/events'
curl --fail -H 'Accept: application/prs.hal-forms+json' -H "Authorization: Bearer $ACCESS_TOKEN" 'http://localhost:18081/v1/me'
```

- **Phân trang**: `cursor` là chuỗi mờ (tối đa 200 ký tự); client chỉ cần đi theo `_links.next.href` cho đến khi trường này không còn ở trang cuối. Cursor vẫn giữ nguyên hiệu lực khi có mục tin mới xuất hiện ở đầu danh sách.
- **Phân trang bảng xếp hạng và lịch sử sao**: cursor của bảng xếp hạng giữ mọi trang của một lượt đọc trên cùng một lần công bố; cursor của lịch sử sao chỉ điểm kết thúc của cửa sổ cũ hơn kế tiếp. Cursor đúng định dạng nhưng trỏ tới một lần xếp hạng không còn được công bố, một vị trí sau hạng 100, hoặc một cửa sổ lịch sử sao nằm ngoài lịch sử đã lưu của repository sẽ trả về `400`.
- **Lưu đệm (caching)**: `GET /v1`, `GET /v1/feed/items`, và `GET /v1/feed/items/{id}` gửi `Cache-Control: public, max-age=60` kèm `ETag` mạnh và trả về `304 Not Modified` khi khớp `If-None-Match`. Bảng xếp hạng và repository gửi `max-age=300`, lịch sử sao gửi `max-age=3600`, với cùng cách xử lý `ETag`. `GET /v1/me` gửi `Cache-Control: private, no-store`, `Vary: Authorization, Accept`, và không gửi `ETag`.

## Giấy phép phụ thuộc

Phiên bản NuGet nằm trong [Directory.Packages.props](../../../Directory.Packages.props) và lock file của từng project. Các script đối chiếu gói đã restore với policy chung. Fractions đóng gói văn bản BSD-2-Clause. Script kiểm tra tệp giấy phép bằng SHA-256.

| Phụ thuộc chạy độc lập | Phiên bản | Giấy phép |
|---|---|---|
| .NET SDK | 10.0.405, ghim trong global.json | MIT |
| Aspire CLI | 17.0.0 | MIT |
| dotnet-ef | 10.0.16 | MIT |
| PostgreSQL kèm pgvector | PostgreSQL 18, pgvector 0.8.7 | PostgreSQL |
| Valkey | 9.2.0 | BSD-3-Clause |
| RabbitMQ management | 4.3.7 | MPL-2.0 |
| Grafana OTEL LGTM | 0.41.1 | Dự án image Apache-2.0, các thành phần AGPL-3.0 |
| k6 | 2.4.0 | AGPL-3.0 |
| oasdiff | 1.39.0 | Apache-2.0 |
| Spectral | 6.17.1 | Apache-2.0 |
| actions/setup-dotnet | 6.1.0 | MIT |

Các Git hook và công cụ GitHub Actions dùng chung được ghi trong [bộ luật workspace](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/dependencies-and-licences.md).
