# Báo cáo thực hành — Hệ thống giám sát cảm biến IoT

## 1. Phạm vi và kết quả kiểm tra API

Đối chiếu mã nguồn hiện tại trong `src/` cho thấy đủ cả năm API tối thiểu; không cần thêm endpoint. API là minimal API khai báo trong `Sensor.Api/Program.cs`:

| Method và route | Kết quả |
|---|---|
| `POST /sensors` | Kiểm tra tên/loại/vị trí và ngưỡng hữu hạn `min < max`; lưu sensor, trả `201 Created` và `SensorDto` có ID, tên, loại, vị trí, ngưỡng, thời điểm tạo. |
| `POST /sensors/{id}/readings` | Kiểm tra giá trị hữu hạn và sensor tồn tại; enqueue `SensorReadingReceivedEvent`, trả `202 Accepted` với correlation ID, sensor ID, value, recordedAt. |
| `GET /sensors` | Danh sách `SensorDto` (có thể lọc `keyword`). |
| `GET /sensors/{id}/readings/latest` | Reading mới nhất đã được Worker lưu; trả ID reading/sensor, tên sensor, thời điểm, giá trị, ngưỡng, `isAlert`, `alertMessage`, `severity`. |
| `GET /sensors/{id}/readings?from=...&to=...` | Lịch sử theo hai biên tùy chọn, inclusive, sắp xếp mới nhất trước và giới hạn 500 dòng. Trả cùng các trường reading như `/latest`. |

Đăng ký sensor được ghi vào SQLite đồng bộ bởi API. Reading chỉ được ghi DB sau khi `Monitor.Worker` xử lý message; vì vậy `202` có nghĩa là đã xếp hàng, không xác nhận hoàn tất lưu DB/cảnh báo. ID sensor không tồn tại trả `404 SENSOR_NOT_FOUND`; thời gian `from > to` trả `400 INVALID_TIME_RANGE`.

## 2. Kiến trúc và luồng dữ liệu

```text
Sensor.Simulator (hoặc PowerShell)
        | POST /sensors, POST /sensors/{id}/readings
        v
Sensor.Api :5277 -- SensorReadingReceivedEvent --> RabbitMQ: sensor.readings
                                                      |
                                                      v
                                                Monitor.Worker
                                                   |       |
                                SQLite/EF Core     |       | nếu vượt ngưỡng
                                data/iot-monitoring.db     |
                                                   |       +--> sensor.alerts
                                                   +----------> sensor.readings.processed
                                                               |
                                               Notification.Service :5062
                                                NotificationHub /hubs/notifications
                                                   | ReceiveReading -> Clients.All
                                                   | ReceiveAlert -> sensor-{id} group
                                                   v
                                               Dashboard.Client(s)
```

`Sensor.Simulator/Program.cs` đăng ký sensor qua API, rồi mỗi 2 giây gửi một giá trị từ chu kỳ `[22.5, 27.0, 36.0, 42.5, 31.0, 12.0, 8.0]`. API nhận request trong `Sensor.Api/Program.cs`; `RabbitMqPublisher.PublishReadingAsync` xuất event bền vững tới queue `QueueNames.SensorReadings` (`sensor.readings`). `Monitor.Worker.Worker.ExecuteAsync` tiêu thụ queue, `ProcessAsync` tra sensor, phân loại severity, lưu reading vào SQLite qua EF Core, rồi publish mọi reading tới `sensor.readings.processed` và chỉ reading vượt ngưỡng tới `sensor.alerts`.

`NotificationConsumer` nhận hai queue. Reading được broadcast bằng `IHubContext<NotificationHub>.Clients.All.SendAsync("ReceiveReading", ...)`; alert được gửi đến `Clients.Group(NotificationHub.SensorGroup(sensorId))` bằng sự kiện `ReceiveAlert`. Dashboard phải nhập `watch <sensor-guid>` để tham gia group `sensor-{guid}` và nhận cảnh báo. `Dashboard.Client/Program.cs` đăng ký hai handler, hiển thị reading/cảnh báo, tự reconnect và phục hồi các group đã theo dõi.

Tên queue được định nghĩa tại `src/Shared.Contracts/QueueNames.cs`: `SensorReadings = "sensor.readings"`, `SensorReadingsProcessed = "sensor.readings.processed"`, `SensorAlerts = "sensor.alerts"`. RabbitMQ dùng cổng AMQP `5672`; Management UI ở `15672`. Cổng API là `5277`; cổng notification/SignalR là `5062`.

Với ngưỡng mặc định `[15,35]`, `Monitor.Worker.ProcessAsync` đặt `Normal` khi nằm trong ngưỡng; nếu ngoài ngưỡng, độ vượt dưới 20% độ rộng ngưỡng thì `Warning`, từ 20% trở lên thì `Critical`. Do độ rộng là 20, giá trị `36` là Warning; `39` đúng biên Critical; `42.5` là Critical. Worker lưu snapshot tên/ngưỡng/thời điểm/giá trị và cờ `IsAlert` cùng `AlertMessage`, `Severity` để API truy vấn.

## 3. Bốn tình huống kiểm thử có chủ đích

Chạy `docker compose up -d`, sau đó mở riêng Sensor.Api, Monitor.Worker, Notification.Service và Dashboard.Client như hướng dẫn trong README. Dừng Sensor.Simulator khi thực hiện kiểm thử thủ công để chu kỳ giá trị của nó không làm nhiễu latest/history. Trong PowerShell khai báo hàm tiện ích và tạo sensor dùng chung:

```powershell
$base = 'http://localhost:5277'
function Send-Reading($sensorId, [double]$value) {
  Invoke-RestMethod -Method Post -Uri "$base/sensors/$sensorId/readings" `
    -ContentType 'application/json' `
    -Body (@{ value = $value; recordedAt = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json)
}
$sensor = Invoke-RestMethod -Method Post -Uri "$base/sensors" `
  -ContentType 'application/json' `
  -Body (@{ name='TN-Lab'; type='Temperature'; location='Lab A'; minThreshold=15; maxThreshold=35 } | ConvertTo-Json)
$id = $sensor.id
$sensor | ConvertTo-Json -Depth 5
```

Trong Dashboard.Client chạy `watch $id` thay `$id` bằng GUID thực tế.

### TN1 — Đăng ký sensor và gửi giá trị dưới ngưỡng

**Mục tiêu kiểm thử:** xác nhận đăng ký sensor, nhận reading trong ngưỡng, lưu DB và không phát alert.

**Thao tác:** Dùng lệnh tạo sensor ở đầu mục. Sau đó:

```powershell
Send-Reading $id 22.5
Start-Sleep -Seconds 2
Invoke-RestMethod "$base/sensors/$id/readings/latest" | ConvertTo-Json -Depth 5
```

**Kết quả thực tế (chạy 2026-12-07):** Sensor `66e87a13-ac60-4027-9081-3aea0540ddd4` được tạo với HTTP `201`; POST reading trả HTTP `202`; latest trả HTTP `200`:

```json
{"id":"66e87a13-ac60-4027-9081-3aea0540ddd4","name":"TN-Lab-Real","type":"Temperature","location":"Lab A","minThreshold":15,"maxThreshold":35,"createdAt":"2026-12-06T18:18:27.2029068Z"}
{"correlationId":"db3fec43-c615-473f-8daa-fb04c648449c","status":"Queued","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":22.5,"recordedAt":"2026-12-06T18:18:29.4238783Z"}
{"id":"db3fec43-c615-473f-8daa-fb04c648449c","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":22.5,"recordedAt":"2026-12-06T18:18:29.4238783Z","isAlert":false,"alertMessage":null,"sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Normal"}
```

Worker log: `[db3fec43-c615-473f-8daa-fb04c648449c] TN-Lab-Real=22.5 Normal`. Dashboard log: `[READING] 2026-12-06T18:18:29.4238783Z TN-Lab-Real (66e87a13-ac60-4027-9081-3aea0540ddd4) = 22.5; range [15, 35] status=Normal`. Trong phiên này không xuất hiện `[ALERT/...]` cho reading đó.

**Giải thích trong code:** `Program.cs` của Sensor.Api tạo sensor và chỉ enqueue reading. `Worker.ProcessAsync` so sánh giá trị/ngưỡng và persist. Chỉ nhánh `if (isAlert)` publish `sensor.alerts`, nên TN1 không tạo alert.

### TN2 — Gửi giá trị vượt ngưỡng

**Mục tiêu kiểm thử:** kiểm tra nhánh vượt ngưỡng, lưu cờ, publish queue và chuyển realtime tới dashboard đã theo dõi sensor.

**Thao tác:**

```powershell
Send-Reading $id 36
Start-Sleep -Seconds 2
Invoke-RestMethod "$base/sensors/$id/readings/latest" | ConvertTo-Json -Depth 5
```

**Kết quả thực tế:** POST trả `202`, latest trả `200`; payload lưu cờ cảnh báo và severity:

```json
{"correlationId":"0d0ffd42-965d-42d7-b5ab-8747a7fabfaf","status":"Queued","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":36,"recordedAt":"2026-12-06T18:18:31.7544611Z"}
{"id":"0d0ffd42-965d-42d7-b5ab-8747a7fabfaf","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":36,"recordedAt":"2026-12-06T18:18:31.7544611Z","isAlert":true,"alertMessage":"TN-Lab-Real reading 36 is outside [15, 35].","sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Warning"}
```

Worker log: `[0d0ffd42-965d-42d7-b5ab-8747a7fabfaf] TN-Lab-Real=36 Warning`. Dashboard đã chạy `watch` cho ID này và ghi `[READING] ... = 36; range [15, 35] status=Warning`, tiếp theo `[ALERT/Warning] TN-Lab-Real (...) at Lab A: TN-Lab-Real reading 36 is outside [15, 35].` TN3 xác nhận tiếp giá trị `42.5` tạo `[ALERT/Critical]`.

**Giải thích trong code:** `Worker.ProcessAsync` quyết định `isAlert`/`severity`, persist entity, publish `SensorReadingProcessedEvent` tới `sensor.readings.processed`, sau đó publish `SensorAlertEvent` tới `sensor.alerts`. `NotificationConsumer` chuyển hai event sang SignalR; `NotificationHub.SensorGroup` dựng tên group và Dashboard gọi `WatchSensor`.

### TN3 — Latest và lịch sử theo thời gian

**Mục tiêu kiểm thử:** kiểm tra latest và truy vấn khoảng thời gian, thứ tự và các trường SensorReadingDto.

**Thao tác:** Tạo hai reading với thời điểm rõ ràng để tránh phụ thuộc thời gian chờ:

```powershell
$from = [DateTime]::UtcNow.AddMinutes(-1).ToString('o')
Send-Reading $id 27
Start-Sleep -Seconds 1
Send-Reading $id 42.5
Start-Sleep -Seconds 2
$to = [DateTime]::UtcNow.AddMinutes(1).ToString('o')
Invoke-RestMethod "$base/sensors/$id/readings/latest" | ConvertTo-Json -Depth 5
Invoke-RestMethod "$base/sensors/$id/readings?from=$([uri]::EscapeDataString($from))&to=$([uri]::EscapeDataString($to))" | ConvertTo-Json -Depth 5
```

**Kết quả thực tế:** Latest và history đều trả HTTP `200`; latest là `42.5/Critical`. History chứa đúng bốn reading đã gửi trong TN1–TN3, theo thứ tự mới nhất trước:

```json
{"id":"fbac327c-9b93-476c-be01-24c80d218e84","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":42.5,"recordedAt":"2026-12-06T18:18:34.7995773Z","isAlert":true,"alertMessage":"TN-Lab-Real reading 42.5 is outside [15, 35].","sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Critical"}
```

```json
[{"id":"fbac327c-9b93-476c-be01-24c80d218e84","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":42.5,"recordedAt":"2026-12-06T18:18:34.7995773Z","isAlert":true,"alertMessage":"TN-Lab-Real reading 42.5 is outside [15, 35].","sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Critical"},{"id":"3811f0ee-f1a3-4901-a735-4607ac4a3e85","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":27,"recordedAt":"2026-12-06T18:18:33.7747301Z","isAlert":false,"alertMessage":null,"sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Normal"},{"id":"0d0ffd42-965d-42d7-b5ab-8747a7fabfaf","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":36,"recordedAt":"2026-12-06T18:18:31.7544611Z","isAlert":true,"alertMessage":"TN-Lab-Real reading 36 is outside [15, 35].","sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Warning"},{"id":"db3fec43-c615-473f-8daa-fb04c648449c","sensorId":"66e87a13-ac60-4027-9081-3aea0540ddd4","value":22.5,"recordedAt":"2026-12-06T18:18:29.4238783Z","isAlert":false,"alertMessage":null,"sensorName":"TN-Lab-Real","minThreshold":15,"maxThreshold":35,"severity":"Normal"}]
```

**Giải thích trong code:** Hai handler `MapGet` của `Sensor.Api/Program.cs` lọc `SensorReadings`; history áp điều kiện `RecordedAt >= from` và `<= to`, sort giảm dần rồi `Take(500)`. `AppDbContext` ánh xạ bảng và chuyển đổi DateTime SQLite về UTC.

### TN4 — ID chưa đăng ký và RabbitMQ ngừng hoạt động

**Mục tiêu kiểm thử:** kiểm tra ID sensor lạ, cách client và các service thực sự phản ứng khi RabbitMQ bị dừng.

**Thao tác A — Sensor không tồn tại:**

```powershell
$unknown = [Guid]::NewGuid()
try {
  Invoke-RestMethod -Method Post -Uri "$base/sensors/$unknown/readings" `
    -ContentType 'application/json' -Body (@{ value=20 } | ConvertTo-Json)
} catch { "HTTP $([int]$_.Exception.Response.StatusCode)"; $_.ErrorDetails.Message }
```

**Kết quả thực tế:** HTTP `404`; response body:

```json
{"code":"SENSOR_NOT_FOUND","message":"Sensor 91898882-63da-42eb-a100-895a54a7ca80 was not found."}
```

**Thao tác B — Dừng RabbitMQ:** Dùng khi có thể khởi động lại container sau thử nghiệm.

```powershell
docker compose stop rabbitmq
try { Send-Reading $id 25 } catch { "Request failed: $($_.Exception.Message)" }
docker compose start rabbitmq
```

**Kết quả thực tế khi broker dừng:** request không nhận được HTTP status/body; PowerShell nhận `The underlying connection was closed: The connection was closed unexpectedly.` Log API có `RabbitMQ.Client.Exceptions.BrokerUnreachableException` với endpoint `127.0.0.1:5672`. Kestrel cũng ghi lỗi Windows EventLog (`Cannot open log for source '.NET Runtime'; Access is denied`) khi log ngắt kết nối. Khởi động lại broker xong, API `/health` trả `Healthy`. Log Worker/Notification thu được không có dòng retry trong khoảng quan sát; Notification ghi `Listening for processed readings and sensor alerts.` sau khi consumer nối lại.

**Giải thích trong code:** Kiểm tra tồn tại trong handler `MapPost` của `Sensor.Api/Program.cs` đứng trước `RabbitMqPublisher.PublishReadingAsync`. Publisher khởi tạo kết nối tại `EnsureChannelAsync`; `Worker.ExecuteAsync` và `NotificationConsumer.ExecuteAsync` bắt lỗi ngoài vòng consume và delay 3 giây trước lần thử tiếp.

## 4. Hai điều chỉnh nhỏ — kết quả kiểm chứng thực tế

Hai thay đổi mã nguồn dưới đây chỉ được dùng để đo rồi đã hoàn tác. Mặc định hiện tại vẫn là ngưỡng `[15,35]` và chu kỳ 2 giây.

| Điều chỉnh | Trước khi sửa | Thay đổi, kiểm chứng và khôi phục |
|---|---|---|
| 1. Đổi ngưỡng mặc định simulator | `src/Sensor.Simulator/Program.cs:11` tạo sensor với `[15,35]`. Reading 36 dùng bộ ngưỡng này trả `Warning` (TN2). | Tạm đổi đối số thành `[20,30]`, chạy lại simulator: log đăng ký thật là `thresholds=[20, 30]`; POST mẫu trả `202 Accepted`. Với sensor `71a018e9-724a-4626-847c-85211490c9fe`, gửi `31` trả latest `Warning`, gửi `32` trả `Critical`. Sau đó khôi phục dòng 11 về `[15,35]`. |
| 2. Đổi tần suất gửi | `src/Sensor.Simulator/Program.cs:38` chờ 2 giây. Các timestamp cách nhau xấp xỉ `2.02 s` (ví dụ `18:21:16.118` → `18:21:18.136`). | Tạm đổi `FromSeconds(2)` thành `FromSeconds(1)` và chạy simulator 21 mẫu: timestamp cách nhau khoảng `1.01 s` (ví dụ `18:23:04.274` → `18:23:05.289`); mỗi dòng ghi `202 Accepted`. Đã khôi phục về 2 giây. Dòng console vẫn ghi “Sending every 2 seconds” trong lượt thử 1 giây, do chuỗi thông báo là hằng; nên cập nhật chuỗi này nếu giữ thay đổi tần suất. |

JSON latest thực tế cho giá trị 31 và 32 ở phép thử ngưỡng `[20,30]`:

```json
{"id":"241e7339-8adb-4d06-83a9-52ae41f5a65e","sensorId":"71a018e9-724a-4626-847c-85211490c9fe","value":31,"recordedAt":"2026-12-06T18:22:37.9693609Z","isAlert":true,"alertMessage":"Temperature-DESKTOP-TPDBR2L-952 reading 31 is outside [20, 30].","sensorName":"Temperature-DESKTOP-TPDBR2L-952","minThreshold":20,"maxThreshold":30,"severity":"Warning"}
{"id":"8df2014a-7ad5-4c98-9316-eb45c13c9b76","sensorId":"71a018e9-724a-4626-847c-85211490c9fe","value":32,"recordedAt":"2026-12-06T18:22:39.5087802Z","isAlert":true,"alertMessage":"Temperature-DESKTOP-TPDBR2L-952 reading 32 is outside [20, 30].","sensorName":"Temperature-DESKTOP-TPDBR2L-952","minThreshold":20,"maxThreshold":30,"severity":"Critical"}
```

## 5. Câu hỏi kiến trúc

- **Vai trò `Shared.Contracts`:** định nghĩa request/response DTO và event record chung cho các tiến trình, gồm `SensorReadingReceivedEvent`, `SensorReadingProcessedEvent`, `SensorAlertEvent` và `QueueNames`. Các producer/consumer dùng cùng schema và tên queue, tránh tự định nghĩa payload lệch nhau.
- **Vai trò RabbitMQ:** lưu chuyển event bất đồng bộ giữa API, Worker và Notification.Service. API có thể nhận yêu cầu và enqueue nhanh; Worker độc lập xử lý/lưu DB; Notification.Service tiêu thụ event để đẩy realtime. Điều này tách thời điểm nhận dữ liệu khỏi xử lý/lưu trữ/cảnh báo, dù API vẫn phụ thuộc broker để publish thành công.
- **Vì sao SignalR thay polling:** server chủ động đẩy reading/alert tới các client đang kết nối khi event đến; client không phải gọi API lặp đi lặp lại và nhận dữ liệu trễ theo chu kỳ poll. SignalR đồng thời hỗ trợ broadcast, nhóm sensor và reconnect, phù hợp với `NotificationHub`.

