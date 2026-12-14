# D03 — Software Requirements Specification & RBAC (As-Built)

* **Source of truth:** `src/CrmCommunity.Web/Features/*`, `Common/Security/*`, `Common/Storage/*`
* **Scope:** Chỉ mô tả đúng các chức năng, quy tắc nghiệp vụ và ràng buộc phi chức năng **đã triển khai trong mã nguồn MVP v1**.

---

## 1. Use Case Overview (As-Built)

```plantuml
@startuml
left to right direction
skinparam packageStyle rectangle
skinparam shadowing false
skinparam defaultFontName Arial
skinparam usecase {
  BackgroundColor White
  BorderColor #64748B
}

actor "Nhân viên\n(Active User)" as Employee
actor "Thành viên nhóm\n(Member)" as Member
actor "Quản trị viên nhóm\n(Admin)" as Admin
actor "Chủ nhóm\n(Owner)" as Owner

Employee <|-- Member
Member <|-- Admin
Admin <|-- Owner

rectangle "CRM Community (MVP v1)" {
  package "Tài khoản & Nhóm" {
    usecase "UC-01\nĐăng nhập Cookie" as UC01
    usecase "UC-02\nXem & Tìm kiếm nhóm của tôi" as UC02
    usecase "UC-03\nTạo nhóm mới" as UC03
  }

  package "Nội dung & Tương tác" {
    usecase "UC-17\nXem Bảng tin tổng hợp" as UC17
    usecase "UC-04\nXem Bảng tin nhóm" as UC04
    usecase "UC-05\nĐăng bài viết" as UC05
    usecase "UC-06\nĐính kèm 1 file riêng tư" as UC06
    usecase "UC-07\nXem ảnh / Tải file" as UC07
    usecase "UC-08\nXem & Tải thêm bình luận" as UC08
    usecase "UC-09\nBình luận bài viết" as UC09
    usecase "UC-10\nThả / Đổi / Gỡ Reaction (6 loại)\ntrên Bài viết & Bình luận" as UC10
    usecase "UC-11\nSửa bài của mình" as UC11
    usecase "UC-12\nXóa bài của mình" as UC12
    usecase "UC-21\nSửa bình luận của mình" as UC21
    usecase "UC-13\nXóa bình luận của mình" as UC13
  }

  package "Quản trị Nhóm & Kiểm duyệt" {
    usecase "UC-22\nXem danh sách thành viên" as UC22
    usecase "UC-25\nRời nhóm" as UC25
    usecase "UC-14\nThêm thành viên" as UC14
    usecase "UC-15\nGỡ thành viên khỏi nhóm" as UC15
    usecase "UC-16\nGỡ bài / bình luận vi phạm" as UC16
    usecase "UC-26\nSửa thông tin nhóm" as UC26
    usecase "UC-23\nCấp / Thu hồi quyền Admin" as UC23
    usecase "UC-27\nXóa mềm nhóm" as UC27
  }
}

Employee -- UC01
Employee -- UC02
Employee -- UC03
Employee -- UC17

Member -- UC04
Member -- UC05
UC06 ..> UC05 : <<extend>>\n[khi chọn file]
Member -- UC07
Member -- UC08
Member -- UC09
Member -- UC10
Member -- UC11
Member -- UC12
Member -- UC21
Member -- UC13
Member -- UC22
Member -- UC25

Admin -- UC14
Admin -- UC15
Admin -- UC16
Admin -- UC26

Owner -- UC23
Owner -- UC27

note bottom of UC25
  Áp dụng cho Member và Admin;
  Owner không tự rời để nhóm luôn còn chủ sở hữu.
end note
@enduml
```

---

## 2. Functional Requirements (`FR-01` -> `FR-07`)

| ID | Nhóm chức năng | Hành vi đã triển khai | Route chính |
|---|---|---|---|
| **FR-01** | **Authentication** | Đăng nhập/đăng xuất bằng Cookie (`IsActive == true`), trang `403`, và chuyển nhanh nhân vật mẫu khi chạy `Development`. | `/Auth/Login`, `/Auth/Logout`, `/Auth/DevSwitch` |
| **FR-02** | **Group Management** | Xem danh sách nhóm của tôi (tách nhóm quản trị và nhóm tham gia), tìm theo tên nhóm, tạo nhóm, sửa thông tin và xóa mềm nhóm. | `/Groups`, `/Groups/Create`, `/Groups/{id}/Edit` |
| **FR-03** | **Membership RBAC** | Xem danh sách thành viên (trang riêng hoặc hộp thoại modal), thêm người vào nhóm, đổi vai trò `Member <-> Admin`, gỡ thành viên, rời nhóm. | `/Groups/{id}/Members` (+ các action POST) |
| **FR-04** | **Posts & Dual Feeds** | Đăng, sửa, xóa mềm bài viết trong nhóm; hiển thị **Bảng tin tổng hợp** và **Bảng tin từng nhóm** phân trang composite cursor `(CreatedAtUtc, Id)`. | `/Posts`, `/Groups/{id}`, `/Posts/{id}/Edit` |
| **FR-05** | **Private Attachments** | Đính kèm tối đa 1 file khi tạo bài; kiểm tra dung lượng, đuôi file và magic-byte; lưu ngoài `wwwroot`; xem ảnh inline hoặc tải tài liệu có kiểm tra quyền sống. | `POST /Posts/Create`, `GET /Attachments/{id}` |
| **FR-06** | **Post Detail & Comments** | Xem chi tiết bài viết (trang riêng hoặc modal), xem bình luận theo thời gian tăng dần kèm nút tải thêm (`commentsTake`), thêm/sửa/xóa mềm bình luận. | `/Posts/{id}`, `/Posts/{postId}/Comments` |
| **FR-07** | **Multi-Reactions** | Thả, đổi loại hoặc gỡ 6 loại cảm xúc (`Like`, `Love`, `Haha`, `Wow`, `Sad`, `Angry`) cho cả **Bài viết** lẫn **Bình luận** qua AJAX/Form kèm tổng hợp số lượng theo từng loại. | `POST /Posts/{id}/Like`, `POST /Comments/{id}/React` |

---

## 3. Business Rules & RBAC Matrix

### 3.1. Ma trận Phân quyền Nhóm (RBAC Matrix)

Quyền được kiểm tra **sống trên SQL Server ở từng HTTP request** (không cache role nhóm vào Cookie).

| Hành động | Outsider / Đã bị gỡ | Member | Admin | Owner |
|---|:---:|:---:|:---:|:---:|
| Tạo nhóm mới (người tạo thành `Owner`) | Có *(User active)* | Có | Có | Có |
| Xem Group Feed, Post Detail, Bình luận, Tải/Xem file | `403` | Có | Có | Có |
| Đăng bài (kèm tối đa 1 file `<= 10 MB`), Bình luận, Thả Reaction | `403` | Có | Có | Có |
| Sửa bài viết / bình luận **của chính mình** | `403` | Có | Có | Có |
| Sửa bài viết / bình luận **của người khác** | Không | Không | Không | Không |
| Xóa mềm bài viết / bình luận **của chính mình** | `403` | Có | Có | Có |
| Gỡ (xóa mềm) bài viết / bình luận **của thành viên khác** | `403` | Không | Có | Có |
| Thêm / gỡ `Member` thường | `403` | Không | Có | Có |
| Thêm / gỡ `Admin` hoặc đổi vai trò `Member <-> Admin` | `403` | Không | Không | Có |
| Rời nhóm (`Leave`) | — | Có | Có | Không *(giữ Owner)* |
| Sửa thông tin nhóm (`Name`, `Description`) | `403` | Không | Có | Có |
| Xóa mềm toàn bộ nhóm (`Delete`) | `403` | Không | Không | Có |

### 3.2. Quy tắc nghiệp vụ cốt lõi (`BR-01` -> `BR-06`)

* **`BR-01` (Không gian nhóm đóng):** Mọi bài viết bắt buộc thuộc đúng 1 Group. Bảng tin tổng hợp chỉ gom bài từ những Group mà người dùng đang có membership hiệu lực (`RemovedAtUtc == null`).
* **`BR-02` (Thu hồi quyền tức thì & Bảo toàn lịch sử — `THC-01`):** Khi một thành viên rời hoặc bị gỡ khỏi Group, người đó nhận `403 Forbidden` ngay ở request kế tiếp trên Group Feed, Post Detail, Comment và link file trực tiếp; tuy nhiên các bài viết/bình luận cũ của họ vẫn được giữ lại trong Group.
* **`BR-03` (Quyền tác giả vs Quyền kiểm duyệt):** Không ai (kể cả `Owner` hay `Admin`) được sửa nội dung bài viết/bình luận thay cho tác giả; quản trị viên chỉ có quyền gỡ bỏ (soft delete).
* **`BR-04` (Xóa mềm dây chuyền, không khôi phục ở v1):** Khi xóa mềm Group -> ẩn toàn bộ Post/Comment/Attachment thuộc Group; khi xóa mềm Post -> ẩn toàn bộ Comment/Reaction/Attachment của Post và chặn tải file ngay lập tức.
* **`BR-05` (Độc nhất Reaction):** Mỗi người dùng có tối đa 1 reaction trên 1 Post và 1 reaction trên 1 Comment. Bấm lại cùng loại hiện tại sẽ xóa cứng bản ghi (bỏ thả); bấm sang loại khác sẽ cập nhật `ReactionType` và `UpdatedAtUtc`.
* **`BR-06` (Không có "God-Mode" mặc định):** Không tồn tại tài khoản System Admin đọc xuyên mọi nhóm kín; quyền đọc nội dung phụ thuộc hoàn toàn vào `GroupMembers`.

---

## 4. Non-Functional Requirements & Hard Limits (`NFR`)

| Nhóm NFR | Cơ chế kỹ thuật & Giới hạn cứng trong code | Kiểm chứng |
|---|---|---|
| **Security** | `HttpOnly` + `SameSite=Lax` Cookie (`SecurityStamp` validate mỗi 1 phút); Anti-Forgery Token trên mọi POST; kiểm tra magic-byte (`FileSignatures`), cấm `.svg`/`.html`/`.htm`; chặn path traversal; trả `Cache-Control: private, no-store` + `X-Content-Type-Options: nosniff` khi tải file; khóa cứng `/Auth/DevSwitch` trả `404` ngoài `Development`. | `AttachmentsFeatureTests`, `AuthFeatureTests`, `SqlServerIntegrationTests` |
| **Data Integrity** | Ghi file ra đĩa trước -> commit `Post + Attachment` trong 1 SQL transaction -> nếu lỗi DB thì chạy `DeleteAsync` xóa file bù trừ (`THC-02`); toàn bộ FK dùng `DeleteBehavior.Restrict`; filtered unique index cho `ExternalIdentityId` và `GroupMembers`. | `SqlServerIntegrationTests`, `AppDbContextModelTests` |
| **Performance** | Fan-out on Read dùng `.Select()` DTO projection + `.AsNoTracking()` (tránh Cartesian explosion); composite keyset cursor `(CreatedAtUtc, Id)`; stream file I/O (`80 KB` buffer, không đọc toàn bộ file vào RAM). | `PostsFeatureTests`, `LocalDiskFileStorageTests` |
| **Observability & Limits** | Header `X-Correlation-Id` trên mọi response; endpoint `/health` kiểm tra kết nối SQL Server và quyền ghi thư mục storage; giới hạn cứng: file `<= 10 MB` (tối đa 1 file/bài), `Group.Name <= 120`, `Group.Description <= 500`, `Post.Content <= 5000`, `Comment.Content <= 1000`. | `SqlServerHealthCheck`, `StorageWritableHealthCheck`, `FluentValidation` |
