# gRPC cho Đề tài 06 – Hệ thống giám sát cảm biến IoT

## Tích hợp

gRPC là giao diện unary cho các Sensor Client. `Sensor.Grpc` gọi các route hiện có của `Sensor.Api`; API tiếp tục kiểm tra dữ liệu và đưa reading vào `sensor.readings`. `Monitor.Worker` vẫn lưu SQLite, phân loại alert và phát RabbitMQ event để `Notification.Service` gửi SignalR tới Dashboard. Không có bảng hay thành phần hiện hữu nào bị thay thế.

```text
Sensor gRPC Client -> Sensor.Grpc (.NET 10, HTTP/2) -> Sensor.Api
                                                       -> RabbitMQ -> Monitor.Worker -> SQLite
                                                                    -> Notification.Service -> Dashboard
```

## RPC unary

| RPC | Chức năng |
| --- | --- |
| `RegisterSensor` | Kiểm tra và đăng ký cảm biến qua Sensor API. |
| `SubmitReading` | Kiểm tra sensor, đưa reading vào RabbitMQ qua API, trả correlation ID và severity dự kiến. `Queued` xác nhận enqueue, không xác nhận Worker đã lưu. |
| `GetLatestReading` | Trả reading gần nhất đã lưu bởi Worker. `delay_ms` là công tắc kiểm thử deadline/cancellation, mặc định 0. |
| `GetReadingHistory` | Truy vấn lịch sử theo thời gian UTC; limit 0 dùng 100, giới hạn tối đa 500. |
| `CheckThreshold` | So giá trị với ngưỡng cảm biến và phân loại Normal/Warning/Critical theo quy tắc Worker hiện tại. |

## Cài đặt, build, chạy

Cài .NET 10 SDK, Docker Desktop và chạy từ thư mục gốc repo:

```powershell
dotnet restore IoTMonitoringSystem.slnx
dotnet build IoTMonitoringSystem.slnx
```

Chạy dịch vụ phụ thuộc theo các terminal riêng, theo thứ tự: RabbitMQ (`docker compose up -d`), Sensor API, Monitor Worker, rồi gRPC server:

```powershell
dotnet run --project src/Sensor.Api
dotnet run --project src/Monitor.Worker
dotnet run --project src/Sensor.Grpc
```

gRPC server nghe HTTP/2 h2c tại `http://localhost:5278`. Sensor API mặc định ở `http://localhost:5277`; có thể đổi qua `SensorApi:BaseAddress` trong `appsettings.json` của gRPC server.

Trong terminal thứ năm chạy client mẫu:

```powershell
dotnet run --project src/Sensor.Grpc.Client
```

Client tạo sensor ngưỡng `[15,35]`, gửi lần lượt `22.5`, `36`, `42.5`, thử latest/history, InvalidArgument, DeadlineExceeded và cancellation. Có thể truyền địa chỉ server làm đối số đầu tiên.

## Kết quả chạy trong môi trường hiện tại

Đã chạy build toàn solution và demo RPC thật. Các kết quả dưới đây phản ánh đúng trạng thái môi trường lúc chạy: API và gRPC server hoạt động; Docker Engine/broker không khả dụng.

| Tình huống / đầu vào | Kết quả quan sát được |
| --- | --- |
| Đăng ký `GrpcLab`, Temperature, `[15,35]` | Thành công; trả GUID và ngưỡng. |
| Gửi `22.5`, `36`, `42.5` | Không enqueue được do RabbitMQ không chạy; hết deadline client 2 giây, `DeadlineExceeded`. Đây không phải kết quả nghiệp vụ của một lần gửi thành công. |
| Check threshold `22.5`, `36`, `42.5` | Lần lượt `Normal` (`exceeds=false`), `Warning`, `Critical` (`exceeds=true`); ngưỡng `[15,35]`. |
| Latest/history | Chạy được; `latest` chưa có reading và history rỗng vì broker/Worker chưa xử lý reading. |
| Đăng ký với tên rỗng | `InvalidArgument`, detail `Name, type and location are required.` |
| Latest delay 1500 ms, deadline 200 ms | `DeadlineExceeded`. |
| Latest delay 10000 ms, hủy sau 200 ms | `Cancelled`, `Call canceled by the client.` |
| Dừng gRPC server, gọi client | `Unavailable`, `Error connecting to subchannel.` |

Khi Docker/broker khả dụng, chạy RabbitMQ và Worker trước client để quan sát các giá trị gửi thành công, latest/history có dữ liệu, Warning/Critical được lưu và phát realtime. Tắt máy chủ ở terminal server bằng Ctrl+C rồi chạy client thêm lần nữa để tái hiện `Unavailable`.

## Tái hiện lỗi có chủ đích

Client mẫu tự chạy lỗi validation, deadline và cancellation. Các ví dụ tương đương trong client stub:

```csharp
await client.GetLatestReadingAsync(request, deadline: DateTime.UtcNow.AddMilliseconds(200));
using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
await client.GetLatestReadingAsync(request, cancellationToken: cts.Token);
```

`RpcException.StatusCode` là mã gRPC, không phải HTTP status: `InvalidArgument` (dữ liệu đầu vào sai), `NotFound` (sensor/reading chưa tồn tại), `DeadlineExceeded` (quá hạn), `Cancelled` (client chủ động hủy), `Unavailable` (server/đường truyền không sẵn sàng).

## Chụp minh chứng

1. Chụp terminal server thấy `Now listening ... 5278` và API ở `5277`.
2. Chụp client với `REGISTER`, `CHECK`, `INVALID_ARGUMENT`, `DEADLINE`, `CANCELLATION`.
3. Khởi động Docker, Worker và Notification.Service; chạy client lại, chụp `SUBMIT`, `LATEST`, `HISTORY`, log Worker và Dashboard nhận alert.
4. Dừng gRPC server, gọi client và chụp `Unavailable`.
5. Chụp kết quả `dotnet build IoTMonitoringSystem.slnx` thành công.

## Vai trò thành phần

- `.proto` là hợp đồng RPC và schema message dùng chung.
- Protobuf mã hóa message nhị phân nhỏ gọn và sinh mã C# ở build time.
- Stub là lớp client sinh từ hợp đồng, cung cấp method gọi RPC có kiểu dữ liệu.
- `GrpcChannel` quản lý kết nối HTTP/2 tới địa chỉ server.
- RPC là lời gọi hàm qua mạng; các method ở đây đều unary: một request, một response.
- `RpcException` cung cấp `StatusCode` và detail cho lỗi RPC để client xử lý.
