# Đề tài 06 – Hệ thống giám sát cảm biến IoT

Ứng dụng .NET 11 minh họa xử lý dữ liệu cảm biến bất đồng bộ bằng RabbitMQ, lưu SQLite/EF Core và đẩy dữ liệu/cảnh báo tới Dashboard theo thời gian thực bằng SignalR. Các kỹ thuật trong Thực hành 3.2 được thể hiện bằng gửi tới một connection, broadcast, gửi theo group, lifecycle callbacks và tự kết nối lại.

## Kiến trúc

```text
Sensor.Simulator(s) -> Sensor.Api -> RabbitMQ(sensor.readings)
                                      -> Monitor.Worker -> SQLite (data/iot-monitoring.db)
                                                         -> RabbitMQ(sensor.readings.processed)
                                                         -> RabbitMQ(sensor.alerts)
                                      -> Notification.Service (SignalR Hub)
                                                         -> Dashboard.Client(s)
```

- **Sensor.Api**: đăng ký sensor, nhận reading, đẩy event vào queue và cung cấp API tra cứu. API và Worker dùng chung file SQLite; đường dẫn mặc định được giải về thư mục `data` ở gốc repo, kể cả khi chạy project từ thư mục riêng.
- **Monitor.Worker**: tiêu thụ `sensor.readings`, chụp tên/ngưỡng hiện tại vào bản ghi, đánh giá reading và lưu database. `CorrelationId` là khóa reading để RabbitMQ redelivery không tạo bản ghi trùng. Worker phát mọi reading qua `sensor.readings.processed`, alert qua `sensor.alerts`.
- **Notification.Service**: tiêu thụ hai queue và dùng `IHubContext` phát `ReceiveReading` tới mọi dashboard; `ReceiveAlert` chỉ tới nhóm `sensor-{sensorId}`.
- **Dashboard.Client**: console SignalR client có `WithAutomaticReconnect`, log sự kiện kết nối/ngắt/tái kết nối và tự tham gia lại các sensor group sau reconnect.
- **Sensor.Simulator**: đăng ký sensor mới, in ID để dashboard theo dõi rồi gửi dãy số bình thường, Warning và Critical mỗi 2 giây.

`Warning` là reading vượt ngưỡng dưới/trên nhưng phần vượt nhỏ hơn 20% độ rộng khoảng `[MinThreshold, MaxThreshold]`. `Critical` là phần vượt bằng hoặc lớn hơn 20% độ rộng đó. Reading trong khoảng có severity `Normal`.

## gRPC – Thực hành 5.2 trên đề tài IoT

Đã bổ sung server/client gRPC .NET 10 với các RPC đăng ký sensor, gửi reading, lấy latest/history và kiểm tra threshold. gRPC được đặt trước Sensor API để API tiếp tục đưa readings vào RabbitMQ; Worker, SQLite, Notification.Service và Dashboard được giữ nguyên. Hướng dẫn chạy, kết quả kiểm thử đã thực hiện và phần cần broker để kiểm thử end-to-end nằm tại [src/Sensor.Grpc/README.md](src/Sensor.Grpc/README.md).

## API

Chạy Sensor.Api tại `http://localhost:5277`:

| Method | Route | Mô tả |
| --- | --- | --- |
| `POST` | `/sensors` | Đăng ký sensor cùng ngưỡng; trả `201 Created` và sensor ID. |
| `GET` | `/sensors` | Liệt kê sensor; hỗ trợ lọc tùy chọn `?keyword=...`. |
| `GET` | `/sensors/{id}` | Xem sensor theo ID. |
| `POST` | `/sensors/{id}/readings` | Đưa reading vào RabbitMQ; trả `202 Accepted`. |
| `GET` | `/sensors/{id}/readings/latest` | Reading mới nhất đã được Worker lưu. |
| `GET` | `/sensors/{id}/readings?from=...&to=...` | Lịch sử trong khoảng UTC; tối đa 500 bản ghi gần nhất. |
| `GET` | `/health` | Health endpoint của API. |

Reading gồm sensor ID/tên, thời điểm, giá trị, snapshot ngưỡng, trạng thái cảnh báo, thông điệp và severity.

## Chạy từng terminal

Cần .NET 11 SDK và Docker Desktop. Mở PowerShell tại thư mục gốc repository. Chạy RabbitMQ trước, rồi mở năm terminal riêng theo thứ tự dưới đây (mỗi tiến trình tiếp tục chạy ở terminal của nó):

**Terminal 1 — RabbitMQ**

```powershell
docker compose up -d
docker compose ps
```

Management UI: `http://localhost:15672` (user `iotdemo`, password `iotdemo-pass`); ứng dụng kết nối AMQP tại cổng `5672`.

**Terminal 2 — Sensor.Api** (`http://localhost:5277`)

```powershell
dotnet run --project src/Sensor.Api
```

**Terminal 3 — Monitor.Worker**

```powershell
dotnet run --project src/Monitor.Worker
```

Đợi log `Consuming sensor.readings and persisting to SQLite.`

**Terminal 4 — Notification.Service** (`http://localhost:5062`, Hub `/hubs/notifications`)

```powershell
dotnet run --project src/Notification.Service
```

**Terminal 5 — Sensor.Simulator**

```powershell
dotnet run --project src/Sensor.Simulator
```

Terminal sẽ in `sensorId=...` và gửi mẫu mỗi 2 giây. Ghi lại GUID này để dùng trong lệnh API và dashboard.

**Terminal 6 — Dashboard.Client**

```powershell
dotnet run --project src/Dashboard.Client
```

Trong dashboard nhập `watch <sensorId>` để nhận cảnh báo sensor đó. Có thể mở thêm terminal Dashboard.Client thứ hai/ba để xem broadcast realtime. API và Worker tự tạo/dùng chung `data/iot-monitoring.db`.

Để chạy các tình huống thủ công độc lập với simulator, tạm dừng simulator bằng Ctrl+C trước khi gửi yêu cầu bên dưới.

## Gọi API và chụp minh chứng

Các lệnh sau dùng PowerShell, với API ở `http://localhost:5277`. Tạo sensor kiểm thử và giữ GUID trả về:

```powershell
$sensor = Invoke-RestMethod -Method Post -Uri 'http://localhost:5277/sensors' -ContentType 'application/json' -Body (@{ name = 'Lab-Manual'; type = 'Temperature'; location = 'Lab A'; minThreshold = 15; maxThreshold = 35 } | ConvertTo-Json)
$id = $sensor.id
$sensor | ConvertTo-Json -Depth 5
```

Gửi reading thường (`202 Accepted`, xử lý bất đồng bộ):

```powershell
Invoke-RestMethod -Method Post -Uri "http://localhost:5277/sensors/$id/readings" -ContentType 'application/json' -Body (@{ value = 22.5; recordedAt = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json)
```

Gửi reading vượt ngưỡng (`36` là `Warning` với ngưỡng `[15,35]`; `42.5` là `Critical`):

```powershell
Invoke-RestMethod -Method Post -Uri "http://localhost:5277/sensors/$id/readings" -ContentType 'application/json' -Body (@{ value = 36; recordedAt = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json)
```

Đợi Worker xử lý rồi truy vấn sensor, latest và lịch sử. `from`/`to` là UTC ISO 8601; lịch sử trả tối đa 500 bản ghi mới nhất:

```powershell
Invoke-RestMethod "http://localhost:5277/sensors/$id"
Invoke-RestMethod "http://localhost:5277/sensors/$id/readings/latest"
Invoke-RestMethod "http://localhost:5277/sensors/$id/readings?from=2026-01-01T00:00:00Z&to=2027-01-01T00:00:00Z"
Invoke-RestMethod 'http://localhost:5277/sensors' | ConvertTo-Json -Depth 5
```

Chụp terminal API (HTTP), Worker (severity và `Consuming...`), Dashboard (`[READING]`/`[ALERT/Warning]`) và PowerShell (JSON response) để minh chứng end-to-end. `202 Accepted` chỉ xác nhận event đã được enqueue; latest/history chỉ có sau khi Worker lưu SQLite nên có thể cần đợi ngắn.

Có thể chạy lại các tình huống API TN1–TN4 bằng một lệnh:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/run-tests.ps1
```

Script khởi động RabbitMQ, khởi động các service nếu endpoint chưa sẵn sàng, chạy TN1–TN4, in response/log liên quan và dừng tiến trình dịch vụ do chính script khởi chạy. TN4 dừng RabbitMQ ngắn rồi khởi động lại. Tham số `-KeepServices` giữ các service script đã mở để tiếp tục thử tay.

## Kiểm chứng đa client theo Thực hành 3.2

Trong dashboard, gõ `help` để xem lệnh. Lấy ID bằng `id` ở mỗi cửa sổ.

1. **Một connection**: từ Dashboard 1, chạy `direct <connectionId-Dashboard-2> hello`. Chỉ Dashboard 2 nhận `[DIRECT ...]`.
2. **Broadcast**: chạy `broadcast hello everyone`. Cả ba dashboard đang kết nối đều nhận `[BROADCAST ...]`.
3. **Group**: cho Dashboard 1 và 2 chạy `watch <sensorId>`; để Dashboard 3 ngoài nhóm. Từ một dashboard chạy `group <sensorId> group-only`. Chỉ Dashboard 1 và 2 nhận `[GROUP ...]`; Dashboard 3 không nhận thông điệp group. Khi simulator phát cảnh báo, cùng hai dashboard nhận `[ALERT/Warning]` hoặc `[ALERT/Critical]`. Tất cả dashboard vẫn thấy reading thường qua broadcast `ReceiveReading`.
4. **Tham gia/rời group**: chạy `unwatch <sensorId>`. Cả dashboard đều thấy system notice của thay đổi này; dashboard vừa rời không còn nhận group alert.
5. **SignalR reconnect**: dừng Notification.Service bằng Ctrl+C. Dashboard log `Reconnecting`; khởi động lại `dotnet run --project src/Notification.Service`. Dashboard log `Reconnected` và đăng ký lại các group đã theo dõi. Alert chỉ được nhận khi client đã trở lại group.
6. **API gián đoạn**: dừng Sensor.Api. Simulator đang chạy ghi `[API UNAVAILABLE]`, tiếp tục thử reading tiếp theo. Khởi động lại API; simulator tiếp tục gửi, còn kết nối Dashboard–Notification không bị ảnh hưởng vì chúng không đi qua Sensor.Api.

Có thể gọi API bằng PowerShell để xem lịch sử (thay ID bằng ID simulator đã in):

```powershell
$id = "<sensor-guid>"
Invoke-RestMethod "http://localhost:5277/sensors/$id/readings/latest"
Invoke-RestMethod "http://localhost:5277/sensors/$id/readings?from=2026-01-01T00:00:00Z&to=2027-01-01T00:00:00Z"
```

## Hai thay đổi nhỏ có kiểm chứng

| Thay đổi | Trước | Sau |
| --- | --- | --- |
| 1. Phát system notice khi dashboard tham gia/rời group (`NotificationHub`) | Việc thêm/bớt group chỉ đổi membership phía server; client khác không thấy thao tác. | `WatchSensor`/`UnwatchSensor` phát `SystemNotice` tới tất cả dashboard, kèm connection ID và group. Kiểm thử: gõ `watch`/`unwatch` ở client 1, thấy notice ở client 2/3. |
| 2. Severity theo mức vượt ngưỡng (`Monitor.Worker`, event contracts, Dashboard) | Alert chỉ mang giá trị và nội dung cảnh báo; không phân loại độ nghiêm trọng. | Worker gắn `Warning`/`Critical` dựa trên 20% độ rộng ngưỡng; mức severity được lưu SQLite và chuyển trong payload `SensorAlertEvent`. Kiểm thử: với ngưỡng `[15,35]`, `36` → Warning; `42.5` → Critical; `22.5` → Normal. |

Phần “Trước” mô tả hành vi của code trước hai thay đổi; phần “Sau” đã được chạy kiểm tra end-to-end. Kiểm tra tại máy: tạo sensor ngưỡng `[15,35]`, gửi `22.5`, `36`, `42.5` cho kết quả lần lượt `Normal`, `Warning`, `Critical` trong endpoint lịch sử/latest và trong realtime; ba Dashboard nhận đúng phạm vi group, còn client ngoài group không nhận alert. Dừng đột ngột rồi mở lại Notification.Service cũng tạo `Reconnecting` → `Reconnected` và client tự tham gia lại group. Dừng API trong khi simulator chạy tạo log `[API UNAVAILABLE]`; simulator gửi lại thành công sau khi API mở lại. Lưu ảnh terminal khi trình bày để nộp minh chứng trực quan.

## Mẫu log minh chứng

```text
[CONNECTION] Connected. connectionId=...
[SYSTEM] ... joined sensor-<guid>
[READING] ... = 22.5; range [15, 35] status=Normal
[ALERT/Warning] ... reading 36 is outside [15, 35].
[ALERT/Critical] ... reading 42.5 is outside [15, 35].
[CONNECTION] Reconnecting: ...
[CONNECTION] Reconnected. New connectionId=...; restoring 1 sensor group(s).
```

Với thử nghiệm group, chụp đồng thời output Dashboard 1/2 đang theo dõi và Dashboard 3 ngoài group; với unicast, chụp hai terminal cho thấy chỉ client đích nhận message.

## Build và dừng dịch vụ

```powershell
dotnet restore IoTMonitoringSystem.slnx
dotnet build IoTMonitoringSystem.slnx --no-restore
```

Kết quả build đã xác nhận trong môi trường phát triển: **Build succeeded, 0 warnings, 0 errors**. Dừng các process console bằng Ctrl+C; dừng RabbitMQ bằng `docker compose down` (dữ liệu queue vẫn được giữ trong volume; `docker compose down -v` xóa volume).

> Đây là bản thực hành chạy cục bộ. Các lệnh demo Hub (`SendDirect`, `SendBroadcast`, `SendSensorGroup`) chưa có authentication/authorization; không expose Hub demo trực tiếp ra môi trường công khai.
