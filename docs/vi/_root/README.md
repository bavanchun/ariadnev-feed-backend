---
source: README.md
source_sha256: 0e375314da0176d577d37e41f82d2d842efe37c172eb99edcfb5ddddf618d3ae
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

API lắng nghe ở `http://localhost:18081`. Dịch vụ thu thập phục vụ gRPC ở cổng `18085` và health check HTTP ở cổng `18082`. Dashboard Aspire mở riêng, hiển thị các địa chỉ container và telemetry. API phục vụ Scalar ở `/v1/reference` trong môi trường Development.

```bash
curl --fail -H 'Accept: application/prs.hal-forms+json' http://localhost:18081/v1
curl --fail http://localhost:18081/v1/health
curl --fail http://localhost:18082/v1/health
k6 run load/smoke.js
```

Aspire cấp chuỗi kết nối PostgreSQL, Valkey và RabbitMQ. AppHost tạo bản sao lưu PostgreSQL trong `.local/backups/` và kiểm tra `pg_restore` đọc được bản sao lưu trước khi chạy migration. Với cơ sở dữ liệu quản lý riêng, sao lưu và kiểm tra trước rồi chạy dịch vụ thu thập với `--migrate` và cấu hình `ConnectionStrings__platform` phù hợp.

## Kiểm tra

```bash
dotnet build AriadnevFeed.slnx -warnaserror
dotnet format --verify-no-changes
dotnet test --solution AriadnevFeed.slnx
git diff --exit-code -- api/openapi/v1.json
bash tools/check-packages.sh
bash tools/check-licences.sh
```

Khi build, API sinh [hợp đồng OpenAPI 3.1](../../../api/openapi/v1.json). Bật Docker để chạy test tích hợp. Các test hợp đồng gọi oasdiff từ `PATH`.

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
