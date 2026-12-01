# CRM Community (MVP Độc Lập Bằng .NET 10)

Mạng xã hội nội bộ chạy độc lập xây dựng bằng `.NET 10` (ASP.NET Core MVC), SQL Server + EF Core và cơ chế lưu trữ file riêng tư qua tầng ứng dụng. Thiết kế để triển khai riêng trước và sẵn sàng ghép vào hệ thống CRM nội bộ sau này.

## Khởi Chạy Nhanh (Môi Trường Local Development)

1. Bật SQL Server 2022 bằng Docker:
   ```powershell
   docker compose up -d
   ```
2. Tạo file cấu hình development local từ file mẫu (không bao giờ commit thông tin mật lên git):
   ```powershell
   Copy-Item src/CrmCommunity.Web/appsettings.Development.json.example src/CrmCommunity.Web/appsettings.Development.json
   ```
3. Chạy ứng dụng web (tự động chạy migration và seed tài khoản/nhóm demo khi ở chế độ `Development`):
   ```powershell
   dotnet run --project src/CrmCommunity.Web
   ```
4. Truy cập trình duyệt tại `http://localhost:5200` và kiểm tra endpoint health tại `GET /health`.

### Tài Khoản Demo Đã Seed Sẵn (Chỉ Dùng Ở `Development`)

Tất cả tài khoản demo dùng chung mật khẩu `DemoUser!2026` (hoặc bấm đổi nhanh 1-click trên cụm nút **DEV** ở thanh navbar):
- `owner@demo.local` (Owner của nhóm `Sales Playbook` và `Company Announcements`)
- `member@demo.local` (Member của cả 2 nhóm)
- `outsider@demo.local` (Chỉ là Member của `Company Announcements`, không có quyền vào `Sales Playbook`)

## Kiến Trúc & 3 Đường Nối Tích Hợp CRM

- **1 Web Project + Chia Theo `Features/`**: Gọn nhẹ, không đẻ nhiều assembly/project không cần thiết nhưng vẫn tách bạch ranh giới nghiệp vụ.
- **Schema SQL Riêng (`community`)**: Tránh đụng độ tên bảng/ràng buộc nếu sau này ghép chung database với CRM hiện có.
- **3 Đường Nối Mỏng (Seams) trong `Common/`**:
  1. `ICurrentUser` + `CommunityUser.ExternalIdentityId` (filtered unique index khi khác `NULL`).
  2. `IFileStorage` (`LocalDiskFileStorage` lưu ngoài `wwwroot`, dễ đổi sang NAS hoặc Object Storage).
  3. `IGroupAuthorizationService` (kiểm tra membership và soft-delete sống trên SQL ở mỗi request, không cache role nhóm trong cookie).

## Cấu Trúc Dự Án (Vùng Code Hằng Ngày vs. Config Của .NET)

Hiểu nhanh theo tư duy Flutter / Spring Boot: `src/CrmCommunity.Web/` tương đương thư mục `lib/` bên Flutter (hoặc `src/main/` bên Spring Boot). Khoảng **90% thời gian code hằng ngày** chỉ nằm trong `Features/`, `Views/`, `Data/` và `tests/`.

```text
crm-community/
├── CrmCommunity.sln                     # [Config] File solution quản lý danh sách project (như multi-module pom.xml)
├── docker-compose.yml                   # [Hạ tầng] Container SQL Server 2022 local (port 14333)
├── dotnet-tools.json                    # [Config] Danh sách CLI tool nội bộ (ví dụ: dotnet-ef)
├── .github/workflows/ci.yml             # [Hạ tầng] Pipeline CI trên GitHub Actions
│
├── src/CrmCommunity.Web/                # === PROJECT WEB CHÍNH (tương đương lib/ bên Flutter) ===
│   ├── Features/                        # [SỬA HẰNG NGÀY] Từng mảnh nghiệp vụ: Controller, ViewModel, Validator, Service
│   │   └── Auth/                        #   Ví dụ: AuthController, LoginViewModel, DevPersonas
│   ├── Views/                           # [SỬA HẰNG NGÀY] Giao diện Razor (.cshtml) — giống templates/ Thymeleaf
│   │   ├── Auth/                        #   Trang Login, AccessDenied (403)
│   │   ├── Home/                        #   Trang chủ
│   │   └── Shared/                      #   _Layout.cshtml (navbar, Dev Switcher), Error.cshtml
│   ├── Data/                            # [SỬA HẰNG NGÀY] EF Core DbContext, Entities, Seeder
│   │   ├── Entities/                    #   Các bảng domain (CommunityUser, Group, Post, Attachment...)
│   │   ├── Migrations/                  #   [TỰ SINH] Migration SQL của EF Core (giống Flyway) — tạo bằng CLI, hiếm khi sửa tay
│   │   ├── AppDbContext.cs              #   Cấu hình schema, index, DeleteBehavior.Restrict, soft-delete filter
│   │   └── DevDataSeeder.cs             #   Dữ liệu mẫu cho môi trường Development
│   ├── Common/                          # [LÕI / SEAMS] Interface và implementation dùng chung cho auth/storage
│   │   ├── Abstractions/Seams.cs        #   ICurrentUser, IFileStorage, IGroupAuthorizationService
│   │   ├── Security/                    #   Đọc user hiện tại & kiểm tra quyền nhóm sống trên SQL
│   │   ├── Storage/                     #   LocalDiskFileStorage (lưu ngoài wwwroot)
│   │   └── Health/                      #   Kiểm tra quyền ghi ổ đĩa cho /health
│   ├── Controllers/ & Models/           # [THI THOẢNG SỬA] Khung MVC chung (HomeController, ErrorViewModel)
│   ├── Program.cs                       # [CONFIG] Điểm khởi chạy app, đăng ký DI, Auth & Middleware (như Application.java + SecurityConfig)
│   ├── CrmCommunity.Web.csproj          # [CONFIG] Khai báo .NET 10 và gói NuGet (như pom.xml / pubspec.yaml)
│   ├── appsettings.json                 # [CONFIG] Cấu hình chung không chứa secret (như application.yml)
│   ├── appsettings.Development.json     # [SECRET LOCAL - GITIGNORED] Chuỗi kết nối DB local
│   ├── Properties/launchSettings.json   # [CONFIG] Port chạy local (http://localhost:5200) và biến môi trường
│   ├── wwwroot/                         # [STATIC] Tài nguyên công khai (Bootstrap CSS/JS, site.css) — CẤM lưu file upload riêng tư ở đây
│   ├── storage-data/                    # [RUNTIME - GITIGNORED] Nơi lưu file upload riêng tư trên đĩa local
│   └── bin/ & obj/                      # [BUILD OUTPUT - GITIGNORED] File biên dịch (như target/ hay build/)
│
└── tests/CrmCommunity.Tests/            # === PROJECT TEST (như src/test/java) ===
    ├── CrmCommunity.Tests.csproj        # [CONFIG] Khai báo gói test (xUnit, Mvc.Testing)
    └── *Tests.cs                        # [SỬA HẰNG NGÀY] Unit test & integration test
```

### Bảng Tra Nhanh

| Nhóm | Folder / File | Khi nào cần đụng tới? |
|---|---|---|
| **Code chính (90% thời gian)** | `src/CrmCommunity.Web/Features/`, `Views/`, `Data/Entities/`, `tests/` | Thêm tính năng, sửa logic, sửa giao diện, viết test |
| **Cấu hình app** | `Program.cs`, `*.csproj`, `appsettings*.json` | Khi cài thêm NuGet package, đăng ký DI service mới hoặc đổi cấu hình |
| **Chưa cần quan tâm / không sửa tay** | `bin/`, `obj/`, `Data/Migrations/*.Designer.cs`, `Properties/`, `wwwroot/lib/`, `CrmCommunity.sln` | Do `.NET` / EF CLI tự sinh và quản lý |

## Build & Chạy Test

```powershell
dotnet build
dotnet test
```
