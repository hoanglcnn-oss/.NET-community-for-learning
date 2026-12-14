# D05 — Kịch bản Demo Sản phẩm (4–5 phút)

* **Phiên bản:** MVP v1 (`.NET 10`, SQL Server 2022 schema `community`, `75/75` automated tests passed)
* **Mục tiêu demo:** Chứng minh (1) trải nghiệm mạng xã hội nội bộ chạy thật trên `.NET 10` & SQL Server, (2) 2 bài toán kỹ thuật khó `THC-01` (thu hồi quyền truy cập tức thì) & `THC-02` (bảo vệ file riêng tư + nhất quán file–DB), và (3) khả năng sẵn sàng ghép vào CRM công ty.

---

## 0. Chuẩn bị trước buổi demo (30 giây)

```powershell
cd "D:\lifetime\mxh cho crm\crm-community"
docker compose up -d
dotnet run --project src/CrmCommunity.Web
```

* Mở sẵn trình duyệt tại `http://localhost:5200` (bật sẵn **DevTools -> tab Network** để soi header bảo mật khi cần).
* Chuẩn bị sẵn 2 file test trên Desktop: 1 ảnh `.png`/`.jpg` hợp lệ và 1 file `.svg` (hoặc đổi đuôi `.html` thành `.png`) để test chặn giả mạo magic-byte.

---

## 1. Khởi động, Health Check & Tổng quan giao diện (45 giây)

1. Mở `http://localhost:5200/health` -> chỉ vào kết quả **`Healthy`** *(chứng minh cả SQL Server 2022 lẫn thư mục lưu trữ file riêng tư đều sẵn sàng)*.
2. Mở `http://localhost:5200` -> tự chuyển về `/Auth/Login`.
3. Bấm nhanh **Owner** trên cụm **DEV** ở thanh điều hướng *(giải thích ngắn: nút này khóa cứng chỉ chạy ở `Development`, ngoài Dev trả `404`)*.
4. Lướt nhanh giao diện mới: **Sidebar danh sách nhóm** bên trái (`Sales Playbook`, `Company Announcements`) và **Bảng tin tổng hợp** phân trang cursor.

---

## 2. Đăng bài & Bảo mật file riêng tư `THC-02` (1 phút)

1. Chọn nhóm **`Sales Playbook`** (`/Groups/{id}`), đăng 1 bài viết đính kèm ảnh `.png`/`.jpg` -> ảnh hiển thị trực tiếp trên bài viết.
2. Chỉ nhanh thư mục `storage-data/{yyyy}/{MM}/{guid}.bin` trên máy -> nhấn mạnh file lưu **ngoài `wwwroot`** bằng tên GUID ngẫu nhiên, không thể đoán URL tĩnh.
3. Thử upload file `.svg` hoặc `.html` đổi đuôi thành `.png` -> bị chặn ngay bởi kiểm tra chữ ký nhị phân (**magic-byte** qua `FileSignatures`).
4. Mở tab **Network** trên request `/Attachments/{id}?inline=true` -> chỉ vào 2 header bắt buộc:
   * `Cache-Control: private, no-store` *(trình duyệt/proxy không giữ cache sau khi bị thu hồi quyền)*
   * `X-Content-Type-Options: nosniff` *(chống trình duyệt tự đoán sai kiểu file)*.

---

## 3. Tương tác xã hội & Cô lập quyền nhóm (1 phút)

1. Bấm **Member** (`Lan Member`) trên cụm **DEV**:
   * Mở bài viết vừa đăng trong `Sales Playbook` (qua **Modal chi tiết bài viết** hoặc trang `/Posts/{id}`).
   * Thả/đổi **Multi-Reaction (6 loại cảm xúc)** trên cả bài viết lẫn bình luận -> cập nhật tức thì qua AJAX không tải lại trang.
   * Viết 1 bình luận mới và mở/tải file đính kèm của `Owner` thành công.
2. Bấm **Outsider** (`Tuan Outsider`):
   * Chỉ ra nhóm `Sales Playbook` **biến mất hoàn toàn** khỏi Sidebar và Bảng tin tổng hợp.
   * Dán thẳng URL `/Groups/{id}` hoặc `/Attachments/{id}` của `Sales Playbook` -> nhận ngay **`403 Forbidden`**.

---

## 4. Thu hồi quyền tức thì `THC-01` (1 phút — Điểm nhấn chốt hạ)

1. Đổi lại **Owner** -> mở **Hộp thoại Quản lý thành viên** ngay trong `Sales Playbook` -> bấm **Gỡ khỏi nhóm** đối với `Lan Member`.
2. Đổi sang **Member** và nhấn **F5** trên trang nhóm / bài viết / dán lại đúng link `/Attachments/{id}` vừa mở được lúc nãy:
   * Bị chặn **`403 Forbidden` ngay ở request kế tiếp** (không cần đăng xuất, không lưu quyền nhóm trong Cookie).
3. Đổi lại **Owner** -> cho thấy các bài viết và bình luận cũ của `Lan Member` vẫn được **bảo toàn lịch sử** trong nhóm.

---

## 5. Kiểm thử tự động & Điểm ghép CRM (45 giây)

1. Chạy nhanh trên terminal:
   ```powershell
   dotnet test --no-restore --verbosity minimal
   ```
   -> Hiện **`75/75 passed`** (bao gồm bộ `SqlServerIntegrationTests` chạy trực tiếp trên SQL Server thật kiểm chứng lại toàn bộ kịch bản `THC-01`, `THC-02` và xóa file bù trừ khi lỗi SQL).
2. Mở nhanh thư mục `docs/` (`D03-hld-architecture.md` & `D03-database-erd.md`) chỉ 2 điểm chốt để collab với team CRM:
   * Toàn bộ 8 bảng nằm gọn trong SQL schema riêng **`community`** (không đụng `dbo` của CRM).
   * Tách sẵn 3 cổng interface (`ICurrentUser` + `ExternalIdentityId`, `IFileStorage`, `IGroupAuthorizationService`) -> lúc ghép vào CRM chỉ cần thay 3 dòng DI trong `Program.cs`, không sửa code nghiệp vụ.

---

## Câu trả lời ngắn cho 3 câu Giám đốc / Tech Lead hay hỏi sau Demo

* **"Sao dùng `.NET 10`, CRM công ty đang chạy `.NET 8` thì sao?"** -> *Code hiện tại gần như tương thích ngược 100% với `.NET 8`; chỉ cần đổi `TargetFramework` về `net8.0`, gói NuGet về `8.0.*` và 1 dòng `MapStaticAssets()` về `UseStaticFiles()` là chạy.*
* **"Nếu CRM muốn dùng giao diện riêng, chỉ gọi API thì sao?"** -> *Logic lõi (`PostFeedService`, `PostAttachmentService`, `IGroupAuthorizationService`, `GroupRolePolicy`) đã tách riêng khỏi View; chỉ cần bọc thêm endpoint JSON mỏng trả về đúng các ViewModel hiện có.*
* **"Còn Video, Thread bình luận kiểu Discord hay ảnh bìa nhóm thì sao?"** -> *Đã ghi rõ vào mục Roadmap v2 trong `D01-project-proposal.md`; kiến trúc và schema hiện tại đã mở sẵn đường để mở rộng không phải đập đi xây lại.*
