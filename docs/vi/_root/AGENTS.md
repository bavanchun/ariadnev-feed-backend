---
source: AGENTS.md
source_sha256: a8f12773976af467e57f64e51a05d9105672acf044f0cb270b039368d7f3850b
---

# Backend AriadnevFeed

Đọc [luật cốt lõi dùng chung](../../../.policy/core.md) và [luật backend](https://github.com/bavanchun/ariadnev-feed/blob/develop/docs/rules/backend-architecture.md) trước khi sửa repo. Workspace sở hữu bộ luật và gói policy.

- `src/` chứa các tầng .NET 10, REST API, dịch vụ gRPC thu thập và AppHost cho môi trường phát triển. Giữ các tầng dùng chung độc lập với host và chia theo module.
- Module Platform sở hữu schema `platform`. Ghi thay đổi trạng thái và sự kiện outbox trong một transaction. Consumer ghi mã lần giao và thay đổi dữ liệu trong một transaction.
- `tests/` chứa các project unit, tích hợp, kiến trúc và hợp đồng API. Test tích hợp dùng dịch vụ thật qua Testcontainers.
- Build API để sinh lại `api/openapi/v1.json`. Làm theo quy trình hợp đồng API của workspace khi sửa API công khai.
- Xem [README](README.md) để chạy AppHost, kiểm tra phụ thuộc và xác minh ở máy local trước khi push. Cập nhật tài liệu tiếng Anh và tiếng Việt cùng nhau.
