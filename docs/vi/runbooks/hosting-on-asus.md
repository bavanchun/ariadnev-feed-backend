---
source: docs/runbooks/hosting-on-asus.md
source_sha256: d398fe93033afb48d9880e3da558a64b15eae1f1f9ee55fa3ce91b10359c6fec
---

# Vận hành backend trên máy ASUS

[Bản gốc tiếng Anh](../../runbooks/hosting-on-asus.md)

Sổ tay vận hành này mô tả cấu trúc thư mục và mạng trên máy chủ ASUS, các quy tắc an toàn, quản lý bí mật và các lệnh khởi động/dừng thủ công khi chạy backend AriadnevFeed bằng Docker Compose phía sau Cloudflare Tunnel.

## Cấu trúc trên máy ASUS

Các thư mục runtime nằm dưới `~/srv/ariadnev-feed/` (quyền `0700`):

- `~/srv/ariadnev-feed/source` — bản checkout sạch của kho mã nguồn dùng để checkout các release tag đã duyệt và build image container tại chỗ.
- `~/srv/ariadnev-feed/releases/<tag>` — bản phát hành theo từng tag.
- `~/srv/ariadnev-feed/current` — thư mục phát hành đang hoạt động được các script trên máy và systemd user unit tham chiếu.
- `~/srv/ariadnev-feed/backups` — bản sao lưu PostgreSQL định dạng custom (`pg_dump -Fc`, quyền `0600`, thuộc sở hữu người dùng).
- `~/srv/ariadnev-feed/state` — các tệp đánh dấu trạng thái bền vững trên máy, bao gồm `state/public-enabled` để bật/tắt việc mở tunnel ra công khai.

Các tệp định nghĩa Compose nằm trong kho backend dưới `deploy/host/`:

- `deploy/host/compose.yaml` — định nghĩa dịch vụ dùng chung không gắn cứng tên project (tham số `-p` luôn được truyền tường minh).
- `deploy/host/projects/production.yaml` và `deploy/host/projects/rehearsal.yaml` — tệp ghi đè theo từng project cho dải mạng cố định, địa chỉ IPv4 tĩnh trên `edge`, CIDR proxy tin cậy và cổng Grafana chỉ nghe trên loopback.
- `deploy/host/compose.release.yaml` và tệp ghi đè bí mật tùy chọn (cả hai đều nằm trong `.gitignore`) — được `deploy/host/compose-up.sh` sinh ra theo từng lần chạy để ghim `ariadnev-feed-api:<tag>` và `ariadnev-feed-ingestion:<tag>` cũng như bỏ ánh xạ của các bí mật tùy chọn chưa được cấp phát.

Tên Compose project và các mạng IPv4 cố định (tất cả nằm trong dải `10.130.224.0/19`, tắt IPv6):

| Thành phần | Production (`ariadnev-feed`) | Diễn tập (`ariadnev-feed-rehearsal`) | Mục đích |
|---|---|---|---|
| Compose project | `ariadnev-feed` | `ariadnev-feed-rehearsal` | Tách biệt container, volume và mạng |
| Mạng `edge` | `10.130.250.0/24` | `10.130.240.0/24` | Bridge cho `cloudflared` (`.10`) và `api` (`.20`) |
| Mạng `data` | `10.130.251.0/24` | `10.130.241.0/24` | `internal: true` (không ra Internet): `api`, `ingestion`, `migrate`, `postgres`, `rabbitmq`, `valkey`, `otel-lgtm` |
| Mạng `egress` | `10.130.252.0/24` | `10.130.242.0/24` | Bridge cho `ingestion` đi lấy nguồn feed bên ngoài |
| Mạng `ops` | `10.130.253.0/24` | `10.130.243.0/24` | Bridge cho `otel-lgtm` |
| Cổng Grafana | `127.0.0.1:13000` | `127.0.0.1:13100` | Giao diện quan sát chỉ mở trên loopback (không mở cổng nào khác) |
| Proxy tin cậy | `10.130.250.10/32` | `10.130.240.10/32` | `Hosting__TrustedProxyNetworks__0` (chỉ tin `cloudflared`) |

Lưu lượng đi vào qua kết nối outbound của Cloudflare Tunnel trên `cloudflared` (`.10`) rồi đến `api` (`.20:8080`) trên bridge `edge` dùng chung. Grafana được công bố trên loopback của máy chủ. Tường lửa và router không cần mở thêm cổng inbound.

## Tường lửa feed trên ASUS

- Bản chụp cấu hình kernel cho thấy `DOCKER-USER` và `DOCKER-FORWARD` đứng trước `ts-forward` và các jump UFW trong `FORWARD`. Trong `INPUT`, `ts-input` đứng trước các jump UFW. Cả hai hook lọc dùng độ ưu tiên 0. `deploy/host/firewall.nft` tạo các hook riêng cho bảng `inet ariadnev_feed` ở độ ưu tiên -10, sau NAT đích và trước các bộ lọc này.
- Các tệp ghi đè Compose dành riêng bốn bridge có tên cố định cho mỗi project. Tường lửa đối chiếu bridge nguồn với subnet IPv4 tương ứng. Luật chặn IPv6 được định tuyến hoặc gửi tới máy chủ và các cặp nguồn IPv4 sai trên những bridge đó. Lưu lượng IPv4 giữa các dịch vụ trên cùng bridge được phép đi qua. Luật chặn chuyển tiếp đến dải riêng, dải dành riêng hoặc đích qua DNAT. TCP 443 công khai đi qua uplink `wlp4s0` hoặc `enp2s0` của ASUS. TCP và UDP 7844 còn yêu cầu địa chỉ nguồn cố định của connector. Ngoại lệ vào máy chủ dành cho DNS trên `172.17.0.1:53` và gói trả lời Grafana thuộc kết nối đã thiết lập từ bridge ops. Lưu lượng đi vào qua các interface khác tiếp tục qua bộ lọc thông thường của máy chủ.
- API, ingestion và connector vẫn dùng bộ phân giải tên dịch vụ của Docker và gửi truy vấn ngoài qua `172.17.0.1`. DNS của feed chỉ dùng UDP 53, giống các container khác trên máy. Luật UFW hiện tại đã cho phép lưu lượng này. Kiểm chứng DNS qua UDP trong rehearsal trước khi chạy production. Kiểm tra lại resolver, uplink, tên bridge và subnet khi mạng máy chủ thay đổi.
- Sau khi được duyệt và cả hai project feed đã dừng, chạy `sudo bash deploy/host/install-firewall.sh` từ bản checkout đã được duyệt. Script kiểm tra tệp luật, cài `/etc/ariadnev-feed-firewall.nft` và `ariadnev-feed-firewall.service` do root sở hữu, rồi khởi động và bật unit tường lửa. Kiểm tra `sudo nft list table inet ariadnev_feed` trước khi chạy một trong hai project. Unit tường lửa được xếp trước Docker khi cả hai cùng khởi động. User unit và script trên máy kiểm tra trạng thái system unit tường lửa trước khi khởi động feed. Nếu unit tường lửa lỗi khi máy khởi động, Docker vẫn có thể tự khởi động lại container feed trước khi có luật cách ly, và `host-audit.sh` sẽ ghi cảnh báo unit chưa active vào bản tóm tắt rồi thoát với mã lỗi. Kiểm chứng khôi phục feed trong buổi diễn tập reboot.
- Để hoàn tác, giữ tunnel ở chế độ riêng tư, dừng cả hai project và ngăn tự động hóa feed khởi động lại chúng. Chạy `sudo bash deploy/host/rollback-firewall.sh`. Script từ chối nếu một trong hai project còn container đang chạy, rồi tắt unit và chỉ xóa bảng feed cùng hai tệp đã cài. Chạy lại các kiểm tra baseline của Capstone và CI sau khi hoàn tác.

Lần triển khai đầu tiên trên ASUS dùng PostgreSQL rỗng và tag đã duyệt có `deploy/host/`. Chỉ triển khai hoặc hoàn tác tới bản phát hành ASUS có bước kiểm tra tường lửa khi khởi động. Duyệt riêng các bước cấu hình vault `ak` trên ASUS, khởi động production, bật tunnel và cài systemd.

## Quy tắc an toàn

- **Chỉ dùng Docker engine gốc (native)**: máy này còn chạy một engine thứ hai, và đó là engine mà Docker context cùng buildx builder mặc định của môi trường đang chọn. `deploy/host/lib.sh` và các user unit có chạy Docker ghim `DOCKER_CONTEXT=default` cùng socket gốc `unix:///var/run/docker.sock`; các script còn ghim `BUILDX_BUILDER=default`. Preflight từ chối mọi thư mục dữ liệu khác `/var/lib/docker`. Trước khi chạy tay một lệnh `docker` cho feed, đặt `DOCKER_CONTEXT=default DOCKER_HOST=unix:///var/run/docker.sock BUILDX_BUILDER=default` cho lệnh đó. Không đổi Docker context toàn cục.
- **Dành riêng tên `ariadnev-feed` cho tự động hóa phát hành production**: chỉ `deploy-release.sh`, `rollback.sh`, `tunnel-on.sh`, `tunnel-off.sh` và các systemd user unit của production (`ariadnev-feed.service`, `ariadnev-feed-tunnel.service`) được phép dùng tên project `ariadnev-feed`. Mọi lần chạy thử nghiệm, diễn tập hoặc kiểm tra phải luôn dùng tên project khác như `ariadnev-feed-rehearsal` hoặc `ariadnev-feed-test`.
- **Không bao giờ gỡ bỏ hoặc dọn sạch production**: không bao giờ chạy `docker compose down`, `docker volume rm`, `docker volume prune`, `docker system prune` hay `docker image prune -a` đối với `ariadnev-feed`. Không có script nào dưới `deploy/host/` thực thi `down`, xóa volume hay prune trên production.
- **Giữ nguyên các chốt chặn tháo dỡ và ngữ cảnh trong `deploy/host/lib.sh`**:
  - `refuse_production_teardown <project>` thoát với mã khác 0 bất cứ khi nào `<project>` là `ariadnev-feed`. `deploy/host/rehearsal-teardown.sh` gọi hàm này trước khi dọn `ariadnev-feed-rehearsal`.
  - `require_release_context` từ chối khởi động production nếu biến `ARIADNEV_DEPLOY_CONTEXT=release` chưa được các script phát hành hoặc điều khiển tunnel thiết lập.
- **Sao lưu và kiểm tra bản sao lưu trước mọi lần migrate**: bất cứ khi nào volume PostgreSQL đã tồn tại, phải tạo bản sao lưu định dạng custom (`pg_dump -Fc`) và kiểm tra đọc được (`pg_restore --list`) ngay trong cùng lượt chạy trước khi thực thi `--ops migrate`. Từ chối chạy migration nếu thiếu bản sao lưu đã kiểm tra trong lượt đó, và dùng migration tương thích kiểu expand-then-contract để việc rollback luôn an toàn.
- **Kiểm soát mở công khai qua `state/public-enabled`**: `~/srv/ariadnev-feed/state/public-enabled` chỉ được tạo bởi `tunnel-on.sh` và chỉ được xóa bởi `tunnel-off.sh`. Production chỉ bật `--profile public` khi tệp đánh dấu này tồn tại, và các lệnh triển khai hay rollback đều bảo toàn trạng thái đó. Vì `docker compose start` không kèm `-f` sẽ khởi động mọi container đang có bất kể profile, việc tắt tunnel phải dừng container `cloudflared`, còn khởi động nội bộ chỉ gọi tường minh các dịch vụ private.
- **Không chạy AppHost hoặc build image trong lúc kiểm tra phát hành/triển khai**: không chạy Aspire AppHost hay build container image khi release gate hoặc deploy đang diễn ra để bảo toàn dư địa RAM trên máy.

## Bí mật

### Danh sách tham chiếu bí mật và cách đưa vào container

`deploy/host/secret-refs.txt` là danh sách duy nhất ánh xạ mỗi biến Compose (`DEPLOY_<suffix>`), hậu tố tham chiếu vault, các dịch vụ nhận bí mật và trạng thái `required` hoặc `optional`. Tên tham chiếu vault được ghép theo dạng `<prefix><suffix>`:

- **Production**: tiền tố `ARIADNEV_PROD_`, môi trường vault `production`.
- **Diễn tập**: tiền tố `ARIADNEV_REHEARSAL_`, môi trường vault `development`.

Các tham chiếu phát triển cục bộ của AppHost (`ARIADNEV_WEB_CLIENT_SECRET`, `GITHUB_OAUTH_CLIENT_ID`, `GITHUB_OAUTH_CLIENT_SECRET`, `GITHUB_API_TOKEN`) không bao giờ được dùng cho hai project trên. Tuyệt đối không in, ghi log hoặc commit giá trị bí mật.

- **Hậu tố bắt buộc**: `POSTGRES_SUPERUSER_PASSWORD`, `POSTGRES_APP_PASSWORD`, `PLATFORM_CONNECTION_STRING`, `RABBITMQ_PASSWORD`, `BROKER_CONNECTION_STRING`, `VALKEY_PASSWORD`, `VALKEY_CONNECTION_STRING`, `WEB_CLIENT_SECRET`, `IDENTITY_SIGNING_PFX`, `IDENTITY_SIGNING_PFX_PASSWORD`, `IDENTITY_ENCRYPTION_PFX`, `IDENTITY_ENCRYPTION_PFX_PASSWORD`, `DATA_PROTECTION_PFX`, `DATA_PROTECTION_PFX_PASSWORD`.
- **Hậu tố tùy chọn**: `GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET`, `GITHUB_API_TOKEN`, `CLOUDFLARE_TUNNEL_TOKEN`.
- **Token GitHub API**: Compose bật việc thu thập repository cho `ingestion`, và khi đó service này từ chối khởi động nếu thiếu token. Hãy lưu `<prefix>GITHUB_API_TOKEN` trước khi triển khai bản phát hành có cấu hình này. Đó là fine-grained personal access token chỉ có quyền đọc repository công khai và có ngày hết hạn, chỉ được mount vào `ingestion`.
- **Slot xoay vòng chứng chỉ (chỉ có trong thời gian chuyển tiếp)**: `IDENTITY_SIGNING_PFX_PREVIOUS`, `IDENTITY_SIGNING_PFX_PREVIOUS_PASSWORD`, `IDENTITY_ENCRYPTION_PFX_PREVIOUS`, `IDENTITY_ENCRYPTION_PFX_PREVIOUS_PASSWORD`, `DATA_PROTECTION_PFX_PREVIOUS`, `DATA_PROTECTION_PFX_PREVIOUS_PASSWORD`.

Compose gắn các bí mật từ biến môi trường `DEPLOY_<suffix>` thành tệp dưới `/run/secrets/`. Vì Docker Compose 5.6.1 từ chối bí mật nguồn `environment:` khi đặt `read_only: true`, các dịch vụ nhận bí mật đặt `read_only: false` nhưng vẫn giữ `no-new-privileges:true` (trong đó `api`, `ingestion`, `migrate`, `valkey` và `cloudflared` giữ thêm `cap_drop: [ALL]`, `tmpfs: [/tmp]` và UID không phải root, còn `postgres` và `rabbitmq` hạ quyền bên trong entrypoint). Hai host .NET nạp `/run/secrets/` qua `SecretsDirectory=/run/secrets`, còn entrypoint của `rabbitmq` ghi `/etc/rabbitmq/conf.d/20-secrets.conf` (`umask 077`, `chown rabbitmq:rabbitmq`) từ `/run/secrets/`.

### Cấp phát ban đầu

Cấp phát bí mật, khởi động Compose có người vận hành và kiểm tra đăng nhập yêu cầu `XDG_RUNTIME_DIR` thuộc sở hữu người chạy, có quyền `0700` và nằm trên tmpfs. Các script tạo thư mục tạm riêng tại đó và dọn khi thoát bình thường hoặc nhận tín hiệu ngắt hay kết thúc.

Chạy `deploy/host/provision-secrets.sh` để sinh các mật khẩu còn thiếu (`openssl rand`), dựng chuỗi kết nối trong bộ nhớ và tạo các chứng chỉ PKCS#12 RSA 3072 (hạn 730 ngày) trong thư mục tạm quyền `0700` dưới `$XDG_RUNTIME_DIR` được hủy bằng `shred` khi thoát:

```bash
# Diễn tập (môi trường vault development)
bash deploy/host/provision-secrets.sh --prefix ARIADNEV_REHEARSAL_ --environment development

# Production (chạy từ bản checkout của release tag đã duyệt)
bash deploy/host/provision-secrets.sh --prefix ARIADNEV_PROD_ --environment production
```

Script kiểm tra sự tồn tại bằng `ak secrets get <ref> --json` (chỉ đọc metadata, không dùng `--reveal`), không bao giờ ghi đè tham chiếu đã có, và chỉ in `<ref> stored` hoặc `<ref> exists`. Các thông tin xác thực ngoài tùy chọn (`GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET`, `GITHUB_API_TOKEN`, `CLOUDFLARE_TUNNEL_TOKEN`) được nhập tương tác bằng `ak secrets set <PREFIX><SUFFIX> --environment <ENV>` tại dấu nhắc ẩn.

### Quy trình xoay vòng theo từng loại bí mật

Dùng `--prefix ARIADNEV_PROD_ --environment production --project production` (và xuất `ARIADNEV_DEPLOY_CONTEXT=release` khi gọi `compose-up.sh`) cho production, hoặc `--prefix ARIADNEV_REHEARSAL_ --environment development --project rehearsal` cho diễn tập.

- **`POSTGRES_APP_PASSWORD` và `POSTGRES_SUPERUSER_PASSWORD`**:
  1. Đổi mật khẩu role đang chạy trong cơ sở dữ liệu trước, cập nhật tham chiếu vault bằng `--force` và dựng lại `PLATFORM_CONNECTION_STRING`:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --project <production|rehearsal> --rotate POSTGRES_APP_PASSWORD
     ```
     (Truyền `POSTGRES_SUPERUSER_PASSWORD` khi xoay vòng mật khẩu superuser.) Script chạy `ALTER ROLE ... PASSWORD` qua `docker exec ... psql` đọc giá trị mới từ stdin trước khi cập nhật vault.
  2. Triển khai lại bằng `compose-up.sh` để `api` và `ingestion` nhận tệp `PLATFORM_CONNECTION_STRING` mới và duy trì trạng thái khỏe mạnh.

- **`RABBITMQ_PASSWORD`**:
  1. Đổi mật khẩu broker đang chạy qua `rabbitmqctl change_password`, cập nhật tham chiếu vault bằng `--force` và dựng lại `BROKER_CONNECTION_STRING`:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --project <production|rehearsal> --rotate RABBITMQ_PASSWORD
     ```
  2. Triển khai lại bằng `compose-up.sh` để `rabbitmq`, `api` và `ingestion` nhận thông tin xác thực mới.

- **`VALKEY_PASSWORD`**:
  1. Valkey đọc `--requirepass` khi container khởi động và chạy không lưu xuống đĩa (`--save "" --appendonly no`). Xoay vòng `VALKEY_PASSWORD` và dựng lại `VALKEY_CONNECTION_STRING` trong `ak` vault mà không in giá trị:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --rotate VALKEY_PASSWORD
     ```
  2. Triển khai lại bằng `compose-up.sh` để `valkey` khởi động lại với tệp `/run/secrets/` mới đồng thời `api` và `ingestion` nhận `VALKEY_CONNECTION_STRING` mới cùng lúc.

- **Xoay vòng chứng chỉ PKCS#12 (`IDENTITY_SIGNING_PFX`, `IDENTITY_ENCRYPTION_PFX`, `DATA_PROTECTION_PFX`)**:
  Mỗi loại chứng chỉ hỗ trợ một slot `current` (`0`) và một slot `previous` (`1`) tùy chọn. Data Protection mã hóa khóa mới bằng `current` trong khi giải mã được bằng cả `current` và `previous`.
  1. Xoay vòng loại chứng chỉ mục tiêu để chứng chỉ và mật khẩu hiện hành chuyển sang `*_PREVIOUS` và một chứng chỉ 730 ngày mới trở thành `current`:
     ```bash
     bash deploy/host/provision-secrets.sh --prefix <PREFIX> --environment <ENV> --rotate IDENTITY_SIGNING_PFX
     ```
     (Dùng `IDENTITY_ENCRYPTION_PFX` hoặc `DATA_PROTECTION_PFX` cho các loại còn lại.)
  2. Triển khai lại bằng `compose-up.sh` để các host đang chạy chấp nhận cả `current` lẫn `previous`. Khi xoay vòng `IDENTITY_SIGNING_PFX`, kiểm tra `api` vẫn khỏe mạnh và `/v1/.well-known/jwks` công bố hai khóa ký.
  3. Giữ slot `_PREVIOUS` cho tới khi mọi token/khóa cấp theo chứng chỉ cũ hết hiệu lực (14 ngày theo vòng đời refresh token đối với encryption, vòng đời ID token cộng thời gian cache JWKS đối với signing, và tới khi các khóa Data Protection mã hóa bằng chứng chỉ cũ đã xoay vòng/hết hạn), sau đó xóa các tham chiếu `_PREVIOUS` và triển khai lại một lần nữa.

- **`GITHUB_API_TOKEN`**:
  1. Trước khi token hiện tại hết hạn (`ariadnevfeed.repositories.github.token_expires_in_days`, khi GitHub có báo), tạo một fine-grained token mới trên tài khoản máy, chỉ có quyền đọc repository công khai và có ngày hết hạn.
  2. Lưu token tại dấu nhắc ẩn bằng `ak secrets set <PREFIX>GITHUB_API_TOKEN --environment <ENV> --force`, rồi triển khai lại bằng `compose-up.sh`.
  3. Xác nhận `ariadnevfeed.repositories.github.requests` có đếm kết quả `ok`, rồi thu hồi token cũ trên GitHub.

Xoay vòng `WEB_CLIENT_SECRET`, `GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET` và `CLOUDFLARE_TUNNEL_TOKEN` bằng cách cập nhật tham chiếu tương ứng trong `ak` (cùng phía client/nhà cung cấp tương ứng nếu có) rồi triển khai lại qua `compose-up.sh`.

Quy trình xoay vòng mật khẩu đầu-cuối (`VALKEY_PASSWORD`) và chuyển tiếp chứng chỉ PKCS#12 (`IDENTITY_SIGNING_PFX`, xác nhận `/v1/.well-known/jwks` công bố đồng thời hai khóa qua slot `current` và `previous`) đã được kiểm chứng trên `ariadnev-feed-rehearsal`.

### Dấu nhắc phê duyệt `ak` và các điều kiện phải duyệt lại

Quá trình khởi động cùng hệ thống và tự phục hồi khi gặp sự cố không bao giờ gọi `ak`. Các lượt triển khai có người vận hành bơm bí mật qua gói `age` tạm thời (`ak secrets bundle keygen`, `ak secrets bundle create` và `ak secrets run --bundle`, sau đó `shred -u` ngay khóa và gói), giúp loại bỏ giới hạn tối đa 16 cặp `--env` của `ak secrets run --env` trực tiếp.

Khi `ak` yêu cầu phê duyệt exec-grant (mã thoát `8` khi đang chờ duyệt, `9` khi đang trong thời gian chờ cool-down), chạy `ak secrets approve` trong terminal của bạn cho `/usr/bin/docker` với đúng purpose (`ariadnev-feed` cho production, `ariadnev-feed-rehearsal` cho diễn tập) rồi chạy lại lệnh triển khai. Chọn **Allow for a while** sẽ cấp phép trong cửa sổ 24 giờ. Cần phê duyệt lại khi xảy ra một trong các thay đổi sau:

1. **Hết hạn 24 giờ** của lần phê duyệt **Allow for a while**.
2. **Thay đổi chương trình gọi hoặc fingerprint** (ví dụ cập nhật wrapper gọi lệnh hoặc chạy từ một caller terminal khác).
3. **Cập nhật `/usr/bin/docker`** làm thay đổi hash tệp thực thi Docker.
4. **Khác project slot** (`deploy/host/compose-up.sh` giữ cố định `--project` nên các thư mục release tag mới không tạo slot mới).

## Khởi động và dừng thủ công

Production (`ariadnev-feed`) yêu cầu `ARIADNEV_DEPLOY_CONTEXT=release` và được vận hành qua các script phát hành/tunnel cùng các systemd user unit. Khi máy khởi động lại hoặc khởi động lại các container sẵn có, Docker tái sử dụng trực tiếp các container và điểm gắn `/run/secrets/*` hiện có mà không cần gọi `ak`.

Chạy stack diễn tập (`ariadnev-feed-rehearsal`) thủ công sau khi đã cấp phát bí mật diễn tập và build cục bộ `<image-tag>` (không bật AppHost):

```bash
# 1. Kiểm tra máy trước (thư mục dữ liệu Docker, route chồng lấn, tài nguyên); dừng nếu thất bại
bash deploy/host/preflight.sh

# 2. Chạy database migration (container ops chạy một lần, tự xóa khi thoát)
bash deploy/host/compose-up.sh --project rehearsal <image-tag> --ops bootstrap  # chỉ dùng khi cơ sở dữ liệu chưa có
bash deploy/host/backup.sh --project ariadnev-feed-rehearsal --reason pre-deploy
bash deploy/host/compose-up.sh --project rehearsal <image-tag> --ops migrate

# 3. Khởi động hoặc cập nhật toàn bộ dịch vụ diễn tập và chờ đạt trạng thái healthy
bash deploy/host/compose-up.sh --project rehearsal <image-tag>
bash deploy/host/wait-healthy.sh ariadnev-feed-rehearsal

# 4. Dừng và gỡ bỏ container cùng volume diễn tập (từ chối production)
bash deploy/host/rehearsal-teardown.sh
```

Để tạm dừng và khởi động lại các container diễn tập sẵn có mà không tạo lại bí mật hay đụng tới volume, hãy dừng rồi khởi động tường minh các dịch vụ private theo tên (tránh chạy `docker compose start` không kèm tên dịch vụ vì lệnh đó khởi động mọi container đang có bất kể profile):

```bash
docker compose -p ariadnev-feed-rehearsal stop
systemctl is-active --quiet ariadnev-feed-firewall.service &&
  docker compose -p ariadnev-feed-rehearsal start postgres rabbitmq valkey otel-lgtm ingestion api
```

## Sao lưu và khôi phục

### Vị trí lưu trữ và trạng thái sao lưu ngoài máy chủ

- **Nơi lưu các bản sao lưu**: `~/srv/ariadnev-feed/backups/` (thư mục quyền `0700`) lưu các tệp `pg_dump` định dạng custom thuộc sở hữu người dùng (quyền `0600`, tên `platform-<UTC-timestamp>-<reason>.dump`) đi kèm tệp mã kiểm tra `.dump.sha256`.
- **Backup ngoài máy**. Sao lưu cục bộ dùng ổ ASUS mã hóa LUKS. Khuyến nghị mạnh một bản sao mã hóa ngoài máy trước khi mở dịch vụ cho công chúng.

### Lịch chạy, sao lưu thủ công và chính sách lưu giữ

- **Lịch chạy hằng đêm**: `ariadnev-feed-backup.timer` kích hoạt `ariadnev-feed-backup.service` mỗi đêm lúc `03:30 Asia/Saigon` (`--reason nightly`).
- **Sao lưu thủ công**: chạy bản sao lưu đã kiểm tra theo yêu cầu (ví dụ trước khi triển khai hoặc chạy migration):
  ```bash
  bash deploy/host/backup.sh --project ariadnev-feed --reason pre-deploy
  ```
  Các giá trị hợp lệ của `--reason` gồm `nightly`, `pre-deploy` và `pre-restore` (dùng `--project ariadnev-feed-rehearsal` cho môi trường diễn tập). Trước khi sao lưu, `backup.sh` kiểm tra dung lượng đĩa trống (tối thiểu gấp đôi kích thước bản sao lưu gần nhất cộng thêm 1 GiB trống), ghi luồng `pg_dump` vào tệp `.partial`, kiểm tra bằng `pg_restore --list`, đổi tên sang `.dump` và ghi tệp `.dump.sha256`. Nếu container `postgres` đã tồn tại nhưng đang dừng, `backup.sh` chỉ khởi động `postgres`, chờ đạt trạng thái healthy, thực hiện sao lưu rồi dừng lại như cũ (và báo lỗi rõ ràng nếu volume `<project>_pg-data` tồn tại nhưng thiếu container `postgres`).
- **Chính sách lưu giữ**: sau mỗi lượt `nightly` thành công, `backup.sh` giữ lại **14** bản `nightly` mới nhất, cộng thêm bản mới nhất của mỗi tuần trong **8** tuần ISO gần nhất và **5** bản `pre-deploy` mới nhất, đồng thời xóa các bản cũ hơn cùng tệp `.dump.sha256` tương ứng. Có thể xem trước danh sách sẽ xóa mà không tác động tới tệp bằng `--dry-run`:
  ```bash
  bash deploy/host/backup.sh --project ariadnev-feed --reason nightly --dry-run
  ```

### Khôi phục từ bản sao lưu

Chạy `deploy/host/restore.sh` kèm đường dẫn tệp sao lưu chính xác và cờ xác nhận tường minh:

```bash
bash deploy/host/restore.sh <dump-file> --confirm-production-restore --project ariadnev-feed
```

`restore.sh` từ chối chạy nếu thiếu `--confirm-production-restore` (dùng `--project ariadnev-feed-rehearsal` khi khôi phục trên môi trường diễn tập). Khi chạy, script thực hiện lần lượt:

1. Tạo trước một bản sao lưu an toàn `pre-restore` (`backup.sh --reason pre-restore`).
2. Dừng `api` và `ingestion` (`docker compose stop`, không cần bí mật).
3. Ngắt các kết nối đang mở tới `platform` (`pg_terminate_backend`), rồi xóa và tạo lại cơ sở dữ liệu `platform` thuộc sở hữu `ariadnev_app` (`dropdb --if-exists -U postgres platform`, `createdb -U postgres -O ariadnev_app platform`).
4. Khôi phục sạch bằng `pg_restore --no-owner --role=ariadnev_app -d platform`.
5. Khởi động lại `api` và `ingestion` (`docker compose start`) và kiểm tra trạng thái khỏe mạnh qua `deploy/host/wait-healthy.sh`.

### Kiểm tra khôi phục hằng tuần và theo dõi

- **Lịch kiểm tra hằng tuần**: `ariadnev-feed-restore-check.timer` chạy vào Chủ nhật hằng tuần lúc `04:30 Asia/Saigon` (`ariadnev-feed-restore-check.service` thực thi `deploy/host/verify-restore.sh --project ariadnev-feed`).
- **Phạm vi kiểm tra**: `verify-restore.sh` xác thực mã kiểm tra `.dump.sha256` của bản sao lưu mới nhất, khôi phục vào một container `pgvector` tạm thời chạy ngoại tuyến (`--network none`), giới hạn bộ nhớ và không gắn volume, kiểm tra bảng `__ef_migrations` trong `platform`, `feed`, `identity` và `ingestion` đều có ít nhất một dòng, và cả trong `repositories` khi bản sao lưu có schema đó (khớp với cơ sở dữ liệu đang chạy nếu stack đang hoạt động), đồng thời chỉ in số lượng bản ghi tổng hợp (`feed.items`, `feed.sources` và người dùng `identity`). Bản sao lưu được tạo trước migration đầu tiên của `repositories` không có schema này; script báo là không kiểm tra schema đó thay vì báo lỗi.
- **Kiểm tra kết quả và lỗi**:
  ```bash
  systemctl --user --failed
  journalctl --user -u ariadnev-feed-backup.service -u ariadnev-feed-restore-check.service
  ```

## Cập nhật lên tag mới

Triển khai một release tag đã được duyệt lên production (`ariadnev-feed`) bằng `deploy-release.sh`:

```bash
# Kiểm tra chạy thử (chỉ chạy kiểm tra điều kiện tiên quyết, không thay đổi trạng thái hay container)
bash deploy/host/deploy-release.sh <tag> --check

# Triển khai production đầy đủ
bash deploy/host/deploy-release.sh <tag>
```

Khi thực thi, `deploy-release.sh <tag> [--check]` bảo đảm các bước sau:

1. **Khả năng truy tới từ nhánh chính**: tải các tag, xác minh `<tag>` đi tới được từ `origin/main` (từ chối các tag chưa được hợp nhất vào `main`) và xác minh mọi worktree `~/srv/ariadnev-feed/releases/<tag>` hiện có đều sạch tại commit của tag.
2. **Kiểm tra điều kiện tiên quyết (preflight)**: chạy `deploy/host/preflight.sh` để xác thực Docker daemon và thư mục dữ liệu gốc của nó, các route của máy chồng lấn `10.130.224.0/19` ngoài các bridge riêng của feed, dung lượng đĩa trống, RAM khả dụng, khóa deploy, băm thực thi đã cấp quyền (khi `ak` cung cấp), cấu hình nắp máy `logind`, các tiến trình tự ngủ (idle daemon) và trạng thái tiết kiệm pin Wi-Fi. Khi truyền `--check`, `deploy-release.sh` dừng tại đây và in kế hoạch triển khai mà không làm thay đổi thư mục phát hành, tệp trạng thái hay các container đang chạy.
3. **Sao lưu trước triển khai**. Với cơ sở dữ liệu mới, chỉ khởi tạo và chờ PostgreSQL khỏe qua `--ops bootstrap`. Tạo và kiểm chứng bản dump `pre-deploy` cùng checksum trước mọi migration. Triển khai dừng nếu bước sao lưu thất bại.
4. **Worktree phát hành, migration, chuyển đổi nguyên tử và thiết lập unit**: checkout `<tag>` dưới `umask 022` vào một detached git worktree tại `~/srv/ariadnev-feed/releases/<tag>` (giữ các script và tệp cấu hình mount từ host đọc được bởi UID container không phải root như `postgres`, đồng thời duy trì quyền `0700`/`0600` cho `backups/`, `state/`, `deploy.log` và các tệp ghi đè bí mật), build cục bộ các image `api` và `ingestion`, chạy `--ops migrate` đồng thời ghi kết quả vào `~/srv/ariadnev-feed/state/migration-applied`, chuyển đổi nguyên tử symlink `~/srv/ariadnev-feed/current` rồi cập nhật `state/previous-tag` và `state/deployed-tag`, khởi chạy stack production qua `compose-up.sh`, đợi container khỏe mạnh, cài đặt/cập nhật systemd user unit qua `install-units.sh` và kiểm tra `/v1/health` công khai chỉ khi `~/srv/ariadnev-feed/state/public-enabled` tồn tại (tự động rollback về `previous-tag` nếu bước sau chuyển đổi thất bại).
5. **Lưu giữ và nhật ký kiểm toán**: giữ lại **3** thư mục phát hành mới nhất dưới `~/srv/ariadnev-feed/releases/` cộng thêm bản phát hành được tham chiếu bởi `state/previous-tag` (không bao giờ xóa đích của `current` đang chạy), và ghi nối thêm một dòng duy nhất vào `~/srv/ariadnev-feed/state/deploy.log`. Việc lưu giữ chỉ xóa worktree phát hành và image có tag của feed, đồng thời giữ nguyên bộ nhớ đệm Docker builder dùng chung.

## Rollback

Đưa production quay về bản phát hành trước đó (từ `state/previous-tag`) hoặc một release tag cụ thể còn được giữ lại:

```bash
# Rollback về state/previous-tag
bash deploy/host/rollback.sh

# Rollback về một tag cụ thể
bash deploy/host/rollback.sh <tag>
```

Nếu các image container của bản phát hành đích đã bị dọn, `rollback.sh` tự động build lại chúng từ `~/srv/ariadnev-feed/releases/<tag>` trước khi chuyển lại symlink `current`, cập nhật `state/deployed-tag` và `state/previous-tag`, và khởi động lại stack (tôn trọng `state/public-enabled`).

- **Quy tắc migration tương thích ngược kiểu expand-then-contract**: các migration lược đồ chiều xuôi phải luôn tương thích ngược với bản phát hành trước đó (**expand-then-contract**) để việc rollback tự động hoặc thủ công có thể chạy an toàn các tệp thực thi ứng dụng cũ trên cơ sở dữ liệu đã migrate. Nếu một migration không tương thích ngược, hãy khôi phục bản sao lưu trước khi triển khai thay vì chỉ rollback ứng dụng:
  ```bash
  bash deploy/host/restore.sh <pre-deploy dump> --confirm-production-restore
  ```
- **Thông báo trạng thái migration**: `rollback.sh` đọc `~/srv/ariadnev-feed/state/migration-applied` và in một trong hai thông báo sau:
  - Khi `state/migration-applied` ghi nhận đã có migration được áp dụng cho bản phát hành vừa bị rollback, `rollback.sh` cảnh báo rằng các migration chiều xuôi đã được chạy và không tự động đảo ngược, nhắc người vận hành kiểm tra tính tương thích ngược hoặc khôi phục bằng `deploy/host/restore.sh <pre-deploy dump> --confirm-production-restore`.
  - Khi `state/migration-applied` ghi nhận không có migration nào được áp dụng cho bản phát hành vừa bị rollback, `rollback.sh` thông báo rằng không có schema migration nào được chạy trong lượt triển khai đó.

## Khởi động cùng hệ thống và giám sát

Các container production và các timer sao lưu/kiểm tra khôi phục định kỳ được giám sát bởi trình quản lý systemd ở cấp người dùng (`systemd --user`):

1. **Bật chế độ lingering**: bật lingering một lần cho tài khoản vận hành để `systemd --user` khởi chạy ngay khi máy chủ khởi động mà không cần đăng nhập tương tác và tiếp tục chạy sau khi đăng xuất:
   ```bash
   loginctl enable-linger "$USER"
   ```
2. **Cài đặt các unit**: chạy `deploy/host/install-units.sh` để cài các tệp systemd user unit, tải lại `systemd --user`, và bật các service khởi động cùng máy cùng các timer:
   ```bash
   bash deploy/host/install-units.sh
   ```
3. **`ariadnev-feed.service`**: chạy `deploy/host/wait-docker.sh <seconds>` để thăm dò socket Docker cho tới khi Docker sẵn sàng, khởi động tường minh 6 dịch vụ private (`postgres`, `rabbitmq`, `valkey`, `otel-lgtm`, `ingestion`, `api`) (tái sử dụng các container và điểm gắn `/run/secrets/*` hiện có mà không đọc bí mật từ vault `ak` lúc khởi động máy), rồi chạy `deploy/host/wait-healthy.sh --private-only ariadnev-feed 240` để bước khởi động private không bao giờ chờ khóa lẫn nhau trên `cloudflared` trước khi `ariadnev-feed-tunnel.service` chạy (đồng thời `deploy-release.sh`, `rollback.sh` và `restore.sh` cũng bỏ qua container `cloudflared` đang dừng khi `state/public-enabled` không tồn tại).
4. **`ariadnev-feed-tunnel.service`**: quản lý container tunnel `cloudflared` sau khi `ariadnev-feed.service` đã chạy và được kiểm soát bởi `ConditionPathExists=%h/srv/ariadnev-feed/state/public-enabled`, nên tunnel chỉ tự khởi động cùng hệ thống khi trạng thái mở công khai đang bật.

## Tên miền công khai và tunnel

### Cloudflare Tunnel và định tuyến

- **Tunnel và bí mật trong vault**: production sử dụng Cloudflare Tunnel `ariadnev-feed-asus` chạy trong container `cloudflared` (`10.130.250.10`), xác thực bằng `ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN` (`environment: production`, `kind: token`).
- **Tuyến ứng dụng công khai**: `feed-api.ariadnev.com` → `HTTP` `api:8080` trên mạng `edge` (`10.130.250.0/24`), kèm bản ghi DNS CNAME đi qua proxy Cloudflare.
- **Quy tắc tại Cloudflare edge**:
  - **Bỏ qua cache**: Cache Rule khớp hostname `feed-api.ariadnev.com` đặt ở chế độ **Bypass cache** (`cf-cache-status: DYNAMIC`).
  - **Bắt buộc HTTPS**: Redirect Rule khớp hostname `feed-api.ariadnev.com` chuyển hướng HTTP sang HTTPS (`301 Moved Permanently`), cùng thiết lập Minimum TLS Version `1.2` trên toàn zone.
- **Xoay vòng token tunnel**: tạo/xoay vòng token connector trong Cloudflare Zero Trust, lưu giá trị mới vào `ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN` (`ak secrets set ARIADNEV_PROD_CLOUDFLARE_TUNNEL_TOKEN --environment production --kind token`), rồi chạy lại `ARIADNEV_DEPLOY_CONTEXT=release bash deploy/host/compose-up.sh --project production <tag>` để `cloudflared` nạp token mới.

### Công tắc ngắt mở công khai

`deploy/host/tunnel-on.sh` và `deploy/host/tunnel-off.sh` là hai script duy nhất sở hữu tệp `~/srv/ariadnev-feed/state/public-enabled`:

```bash
# Bật mở tunnel ra công khai
bash deploy/host/tunnel-on.sh

# Tắt ngay việc mở tunnel ra công khai
bash deploy/host/tunnel-off.sh
```

- **`tunnel-on.sh`**: tạo `~/srv/ariadnev-feed/state/public-enabled` (`0600`), khởi chạy `cloudflared` trong `ariadnev-feed` với `ARIADNEV_DEPLOY_CONTEXT=release`, tự động liên kết lại (`link`) `ariadnev-feed-tunnel.service` từ `current/deploy/host/systemd/ariadnev-feed-tunnel.service` và tải lại `systemd --user` nếu thao tác tắt trước đó đã xóa liên kết unit, sau đó bật và khởi động `ariadnev-feed-tunnel.service`.
- **`tunnel-off.sh`**: dừng container `cloudflared`, tắt và dừng `ariadnev-feed-tunnel.service`, đồng thời xóa `~/srv/ariadnev-feed/state/public-enabled` mà không xóa hay sửa đổi các container ứng dụng, dữ liệu cơ sở dữ liệu hay các Docker volume. Nhờ `state/public-enabled` đã bị xóa và `ariadnev-feed.service` chỉ khởi động tường minh 6 dịch vụ private, mọi lần triển khai, rollback và khởi động lại máy chủ sau đó không bao giờ vô tình mở lại tunnel.

### Ghi chú kiểm tra thực tế và khả năng truy cập

- **Endpoint Minimal API chỉ nhận `GET`**: `curl -I` gửi yêu cầu HTTP `HEAD` nên sẽ trả về `405` trên các route chỉ hỗ trợ `GET` như `/v1/feed/items`; hãy kiểm tra header bằng `curl -sS -D - -o /dev/null 'https://feed-api.ariadnev.com/v1/feed/items?limit=5'`.
- **Cổng `8080` ở edge và trên máy ASUS**: Cloudflare edge lắng nghe HTTP trên cổng `8080` của hostname qua proxy và chuyển hướng `301` về `https://feed-api.ariadnev.com/`, trong khi feed trên ASUS không publish cổng gốc `8080` vẫn đóng (`ss -ltnH`).

## Đăng nhập trên production

- **GitHub OAuth App riêng cho production**: `AriadnevFeed`, Homepage URL `https://feed.ariadnev.com`, Authorization callback URL `https://feed-api.ariadnev.com/v1/connect/github/callback`.
- **Tham chiếu vault và xoay vòng bí mật**: lưu thông tin xác thực trong `ARIADNEV_PROD_GITHUB_CLIENT_ID` và `ARIADNEV_PROD_GITHUB_CLIENT_SECRET` (`environment: production`), và giữ Cloudflare Workers secret `OIDC_CLIENT_SECRET` của frontend BFF đúng bằng giá trị của tham chiếu vault `ARIADNEV_PROD_WEB_CLIENT_SECRET`. Khi xoay vòng bí mật GitHub OAuth hoặc bí mật web client, hãy cập nhật cả ở nhà cung cấp/BFF bên ngoài lẫn `ak`, rồi triển khai lại bằng `ARIADNEV_DEPLOY_CONTEXT=release bash deploy/host/compose-up.sh --project production <tag>`.
- **Kiểm tra đầu-cuối (`deploy/host/sign-in-check.sh`)**: kiểm tra luồng đăng nhập GitHub trên production tại `https://feed.ariadnev.com` bằng lệnh:

```bash
bash deploy/host/sign-in-check.sh
```

Script hướng dẫn kiểm tra luồng Authorization Code + PKCE tương tác mà không làm lộ thông tin xác thực hay token:

- **Phạm vi cấp quyền thực thi riêng trên vault**: yêu cầu cấp quyền thực thi `ak` cho `/usr/bin/curl` dưới mục đích `ariadnev-feed-sign-in-check` (tách biệt với quyền cấp cho `/usr/bin/docker` khi triển khai) và truyền `ARIADNEV_PROD_WEB_CLIENT_SECRET` qua gói `age` tạm thời (`ak secrets run --bundle`). Bên trong lệnh gọi `curl` con, bí mật được nạp bằng `curl --variable %WEB_CLIENT_SECRET --expand-user` để không bao giờ xuất hiện trên `argv`.
- **Nhập ẩn và không in token/bí mật**: đọc URL callback chuyển hướng ở chế độ ẩn (`read -rs`), tuyệt đối không in authorization code, PKCE verifier, access/refresh token hay client secret, kiểm tra hồ sơ đã xác thực qua `/v1/me`, thu hồi ngay refresh token vừa cấp và xóa hủy an toàn (`shred -u`) toàn bộ tệp tạm, khóa bundle và header bí mật khi thoát.
- **Lưu ý khi frontend BFF đã chạy công khai**: nếu `https://feed.ariadnev.com/auth/callback` đã được phục vụ trực tiếp phía sau frontend BFF, `/v1/connect/token` có thể trả về `invalid_grant` vì BFF đã đổi authorization code dùng một lần trước đó. Hãy chạy bước kiểm tra này trước khi chuyển lưu lượng công khai sang BFF hoặc dán một callback URL mới được ghi lại trước khi BFF thực hiện trao đổi mã.

## Công suất và dư địa tài nguyên

Số liệu lịch sử đo trên máy HP khi chạy đầy đủ 7 container production (`v0.3.1`, máy chủ `MemTotal: 7.4 GiB`, **`MemAvailable: 3.2 GiB` (`3,338,048 kB`)**, `SwapFree: 13 GiB`):

| Dịch vụ | RSS đo thực tế | Giới hạn cấu hình | Ghi chú |
|---|---|---|---|
| `otel-lgtm` | `702.7 MiB` | `1 GiB` | Grafana, Loki, Tempo chỉ mở trên loopback `127.0.0.1:13000` |
| `api` | `161.9 MiB` | `512 MiB` | .NET API + OpenIddict host |
| `ingestion` | `151.8 MiB` | `384 MiB` | Worker thu thập feed |
| `rabbitmq` | `126.8 MiB` | `512 MiB` | Broker trên mạng `data` |
| `postgres` | `33.23 MiB` | `512 MiB` | PostgreSQL 18 + pgvector |
| `cloudflared` | `24.42 MiB` | `128 MiB` | Kết nối Cloudflare Tunnel hướng ra ngoài |
| `valkey` | `18.25 MiB` | `128 MiB` | Bộ nhớ đệm / lưu giới hạn tốc độ trong RAM |
| **Tổng stack** | **~`1.19 GiB` (`1,219 MiB`)** | **`3.13 GiB` (`3,200 MiB`)** | **Còn 3.2 GiB `MemAvailable` trên máy HP** |

- Kiểm tra RAM khả dụng, CPU, swap và đĩa trên ASUS trước mỗi tác vụ nặng. Chỉ chạy một tác vụ feed nặng tại một thời điểm và chọn lúc CI rảnh cho build image, migration và diễn tập khôi phục. Xác minh Capstone và CI trong khi đo tải.
- **Đo lại giới hạn tốc độ**: các tuyến REST ẩn danh áp dụng chính sách `"rest";q=120;w=60` (đã xác minh trả về HTTP `429`, `Retry-After` và các header `RateLimit` khi gửi dồn dập); cần đo lại giới hạn lưu lượng đã xác thực và lưu lượng đi qua BFF sau khi frontend BFF hoạt động công khai.

## Kiểm tra định kỳ máy chủ

Chạy kiểm tra tình trạng và bảo mật máy chủ theo yêu cầu hoặc theo dõi lượt chạy tự động hằng tuần:

```bash
bash deploy/host/host-audit.sh
```

`deploy/host/install-units.sh` cài đặt `ariadnev-host-audit.timer` (`Persistent=true`) và `ariadnev-host-audit.service` dưới `systemd --user` để chạy `deploy/host/host-audit.sh` mỗi tuần. Mỗi lượt chạy kiểm tra:

- **Gói hệ điều hành chờ cập nhật**: chạy `checkupdates` để kiểm tra các bản cập nhật gói hệ thống hiện có.
- **Cảnh báo bảo mật**: chạy `arch-audit --upgradable` để phát hiện các cảnh báo bảo mật chưa vá ảnh hưởng tới gói đã cài.
- **Hạn dùng chứng chỉ trong vault**: chỉ truy vấn siêu dữ liệu (`ak secrets get <ref> --json`, đọc `data.profile.expiresAt.value` và fallback về `data.expiresAt` phẳng, không bao giờ giải mã giá trị bí mật) cho các chứng chỉ production đã cấu hình và báo lỗi nếu bất kỳ chứng chỉ nào hết hạn trong vòng 60 ngày.
- **Các bất biến sẵn sàng của máy notebook**: xác nhận chính sách gập nắp `logind` là `ignore`, không có daemon ngủ khi rảnh nào đang hoạt động, và chế độ tiết kiệm điện Wi-Fi `wlp4s0` đang tắt (`off`).

Script ghi bản tóm tắt trạng thái không chứa bí mật vào `~/srv/ariadnev-feed/state/host-audit.txt` và thoát với mã khác 0 khi có bất kỳ lỗi nào để sự cố hiển thị trong `systemctl --user --failed`.
