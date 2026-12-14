# Cài đặt và chạy TicketShield

## Thành phần trong gói

- `TicketShield` chứa backend .NET 8, mã nguồn AI, mô hình ONNX và bộ kiểm thử.
- `FE_CapstoneProject` chứa web React, ứng dụng Expo React Native và các thư viện dùng chung.
- `TicketShield-Android.apk`, nếu được đính kèm, là bản Android đã cấu hình kết nối máy chủ online. Mục **Kiểm tra mobile với backend local** hướng dẫn chạy mã nguồn mobile với hệ thống Docker.
- Docker Compose chạy web qua Nginx, sáu dịch vụ backend, PostgreSQL 16, RabbitMQ, Redis và hộp thư Mailpit. Lần đầu cần Internet để tải image và thư viện.

Backend sử dụng ASP.NET Core, EF Core/Npgsql, MediatR, MassTransit, SignalR, YARP và ONNX Runtime. Web sử dụng React, TypeScript và Vite. Mobile sử dụng Expo và React Native. Phiên bản phụ thuộc được khai báo trong các file `.csproj` và `package-lock.json`.

## Khởi động

1. Mở Docker Desktop ở chế độ Linux containers.
2. Đặt hai thư mục `TicketShield` và `FE_CapstoneProject` cạnh nhau.
3. Mở terminal trong `TicketShield`.
4. Chạy `docker compose -f compose.demo.yaml up -d --build`.
5. Vào [web TicketShield](http://localhost:3000) và đăng nhập bằng tài khoản mẫu.

Lần build đầu có thể mất vài phút hoặc lâu hơn tùy đường truyền. Xem dịch vụ đang chạy bằng `docker compose -f compose.demo.yaml ps`. Nếu web vừa mở báo lỗi kết nối, xem tiến trình khởi tạo bằng `docker compose -f compose.demo.yaml logs --tail 60 core-api identity-api mock-organizer-api`.

Dừng bằng `docker compose -f compose.demo.yaml down`. Lệnh này giữ dữ liệu. Lần sau dùng lại lệnh khởi động ở bước 4.

## Tài khoản demo

| Vai trò | Email | Mật khẩu | Chức năng |
|---|---|---|---|
| Quản trị | `admin@ticketshield.vn` | `123456` | Quản lý người dùng, tranh chấp và giải ngân |
| Điều phối hỗ trợ | `moderator@ticketshield.vn` | `123456` | Tiếp nhận và xử lý yêu cầu hỗ trợ |
| Người bán | `linhtranlatao2004@gmail.com` | `123456` | Xác thực vé, đăng bán, xem giải ngân |
| Người mua | `buyer@ticketshield.vn` | `123456` | Xem sàn, giữ vé, xem vé đã mua, gửi yêu cầu hỗ trợ |

Tài khoản trên được tạo trong database local. Email và mã OTP phát sinh trong demo xuất hiện tại [hộp thư local](http://localhost:8025).

## Cấu hình các dịch vụ

| Thành phần | Cấu hình |
|---|---|
| Web và API chính | Web ở `localhost:3000`. Gateway ở `localhost:15000/api/v1`. Identity, Core và Settlement chạy trong mạng Docker ở cổng 5002, 5003 và 5005. |
| Ban tổ chức và kiểm tra giao dịch | MockOrganizer ở `localhost:15001` và dùng gRPC nội bộ cổng 5004. AntiBot Gateway ở `localhost:15006`. |
| PostgreSQL | Các dịch vụ kết nối tới `postgres:5432`. Tên database là `ticketshield_db`, `identity_db`, `organizer_db` và `settlement_db`. Tên người dùng và mật khẩu demo có trong `compose.demo.yaml`. |
| Hàng đợi, bộ nhớ đệm và email | RabbitMQ ở `rabbitmq:5672`, Redis ở `redis:6379`, cổng nhận SMTP là 1025 trong mạng Docker. |
| JWT và xác thực nội bộ | Core và Identity chia sẻ `TICKETSHIELD_DEMO_JWT_SECRET`. Các khóa giữa Core, Ban tổ chức, AntiBot và Settlement dùng chung giá trị tương ứng trong `compose.demo.yaml`. Các giá trị mặc định chỉ dành cho demo local. |

## Dịch vụ bên thứ ba

Bản cài mặc định dùng tài khoản email/mật khẩu để đăng nhập và giữ email phát sinh trong Mailpit. Nếu muốn kiểm tra tích hợp riêng, đặt giá trị thử nghiệm vào một tệp môi trường trên máy chạy rồi dùng `docker compose --env-file <tệp-môi-trường> -f compose.demo.yaml up -d --build`.

| Tích hợp | Biến tùy chọn |
|---|---|
| Google OAuth | `TICKETSHIELD_DEMO_GOOGLE_WEB_CLIENT_ID`, `TICKETSHIELD_DEMO_GOOGLE_ANDROID_CLIENT_ID` |
| Cloudflare Turnstile và Google reCAPTCHA | `TICKETSHIELD_DEMO_TURNSTILE_SITE_KEY`, `TICKETSHIELD_DEMO_TURNSTILE_SECRET`, `TICKETSHIELD_DEMO_RECAPTCHA_SITE_KEY`, `TICKETSHIELD_DEMO_RECAPTCHA_SECRET` |
| Cloudinary, Gemini và BankLookup | Các biến có tiền tố `TICKETSHIELD_DEMO_CLOUDINARY_`, `TICKETSHIELD_DEMO_GEMINI_` và `TICKETSHIELD_DEMO_BANKLOOKUP_` trong Compose |
| VietQR và SePay | Các biến `TICKETSHIELD_DEMO_VIETQR_*` và `TICKETSHIELD_DEMO_SEPAY_TOKEN` dùng cho tài khoản thử nghiệm. Luồng thanh toán qua nhà cung cấp cần cấu hình riêng. |

### Kiểm tra với SMTP thật

Tạo `.env.live` trong thư mục `TicketShield`. Tệp này lưu riêng trên máy chạy hoặc được cấp riêng cho người chấm. Giữ các giá trị bí mật bên ngoài ZIP và Git.

```dotenv
TICKETSHIELD_SMTP_HOST=smtp.gmail.com
TICKETSHIELD_SMTP_PORT=587
TICKETSHIELD_SMTP_SENDER=
TICKETSHIELD_SMTP_USERNAME=
TICKETSHIELD_SMTP_PASSWORD=
TICKETSHIELD_DEMO_GEMINI_KEY=
```

Điền địa chỉ gửi, tên đăng nhập và thông tin xác thực của SMTP. Với Gmail, dùng mật khẩu ứng dụng nếu tài khoản hỗ trợ. Điền key Gemini nếu muốn kiểm tra Ticky với Google.

Nếu đã chạy cấu hình mặc định, dừng hộp thư cũ bằng `docker compose -f compose.demo.yaml stop mailpit`. Sau đó chạy cấu hình SMTP thật bằng Docker Compose 2.24.4 trở lên.

```powershell
docker compose --env-file .env.live -f compose.demo.yaml -f compose.live.yaml up -d --build
```

Chế độ này gửi email qua nhà cung cấp SMTP đã khai báo. Dùng địa chỉ người nhận mà bạn kiểm soát khi kiểm tra đăng ký hoặc đặt lại mật khẩu. Các khóa của dịch vụ ngoài khác dùng biến tương ứng trong bảng trên.

Nếu đã có tệp cấu hình riêng với các biến `SMTP__*`, `ORGANIZERRESALE__SMTP__*` hoặc `CLOUDINARY__*`, truyền đường dẫn tệp đó qua `--env-file`. Với một bản xuất cũ, kiểm tra có `AIASSISTANT__GEMINI__APIKEY` hoặc `TICKETSHIELD_DEMO_GEMINI_KEY` nếu cần kiểm tra Gemini.

Nếu đã có quyền đọc cấu hình demo trên Doppler, có thể cấp khóa ngay khi chạy. Lệnh dưới đây dùng config `dev` của nhóm. Chọn config được cấp riêng khi giảng viên cần chạy.

```powershell
doppler run --no-fallback --project ticketshield_key --config dev -- docker compose -f compose.demo.yaml -f compose.live.yaml up -d --build
```

## Kiểm tra mobile với backend local

1. Trong PowerShell, đặt `$env:TICKETSHIELD_DEMO_API_BIND_IP='0.0.0.0'` trên mạng riêng trước khi chạy lại lệnh Compose.
2. Cho điện thoại và máy chạy Docker vào cùng một mạng nội bộ.
3. Từ `FE_CapstoneProject`, chạy `npm ci` bằng Node.js 22.
4. Tạo `apps/mobile/.env.local` và đặt `EXPO_PUBLIC_APP_ENV=development`, `EXPO_PUBLIC_API_BASE_URL=http://<IP-máy-chạy-Docker>:15000/api/v1`, `EXPO_PUBLIC_ORGANIZER_API_BASE_URL=http://<IP-máy-chạy-Docker>:15006` và `EXPO_PUBLIC_MOCK_ORGANIZER_API_BASE_URL=http://<IP-máy-chạy-Docker>:15001`.
5. Chạy `npm run dev:mobile` và mở dự án bằng bản Expo Go tương thích với Expo SDK trong `apps/mobile/package.json`.
