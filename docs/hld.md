# D03 — High-Level Architecture & CRM Integration Interfaces (As-Built)

* **Source of truth:** `src/CrmCommunity.Web/Program.cs`, `Common/`, `Features/`
* **Architecture Style:** Single-Project Modular Monolith (tổ chức theo Feature Slices + 3 cổng interface tách biệt hạ tầng).

---

## 1. High-Level Component & Interaction Diagram

Sơ đồ dưới đây thể hiện các thành phần thực tế trong `CrmCommunity.Web` và **luồng gọi trực tiếp giữa các module**:

```mermaid
flowchart TD
    Browser["Browser\n(Razor Views + Bootstrap 5 + Fetch AJAX)"]

    subgraph WebHost["CrmCommunity.Web (.NET 10)"]
        Pipeline["HTTP Middleware Pipeline\n(nosniff, X-Correlation-Id, Cookie Auth, Authorization)"]

        subgraph Controllers["Feature Controllers & Shared Domain Services"]
            AuthC["AuthController\n(Login / Logout / DevSwitch)"]
            GroupsC["GroupsController +\nGroupRolePolicy"]
            PostsC["PostsController"]
            CommentsC["CommentsController"]
            LikesC["LikesController +\nReactionCatalog"]
            AttachC["AttachmentsController"]

            FeedSvc["PostFeedService\n(Fan-out on Read + Cursor)"]
            PostAttachSvc["PostAttachmentService +\nAttachmentValidator"]
        end

        subgraph Interfaces["3 CRM Integration Interfaces (Common/Abstractions)"]
            ICUser["ICurrentUser\n(HttpContextCurrentUser)"]
            IGAuth["IGroupAuthorizationService\n(GroupAuthorizationService)"]
            IFStore["IFileStorage\n(LocalDiskFileStorage)"]
        end

        Pipeline --> AuthC & GroupsC & PostsC & CommentsC & LikesC & AttachC

        GroupsC -- "Render Group Feed" --> FeedSvc
        PostsC -- "Render Home/Filtered Feed" --> FeedSvc
        PostsC -- "Create Post + Upload" --> PostAttachSvc

        GroupsC & PostsC & CommentsC & LikesC & AttachC --> ICUser
        GroupsC & PostsC & CommentsC & LikesC & AttachC & FeedSvc --> IGAuth
        PostAttachSvc & AttachC --> IFStore
    end

    SqlDb[("SQL Server 2022\nSchema: community")]
    Disk[("Private Disk Storage\n(storage-data/ outside wwwroot)")]
    FutureCrm["Company CRM\n(Future Host / SSO / Shared Storage)"]

    AuthC & GroupsC & PostsC & CommentsC & LikesC & AttachC & FeedSvc & PostAttachSvc & IGAuth --> SqlDb
    IFStore --> Disk
    FutureCrm -. "Chỉ thay DI binding, giữ nguyên Features/" .-> Interfaces
```

### Tóm tắt tương tác nội bộ giữa các Module
* **`PostFeedService` dùng chung cho 2 nơi:** Cả `PostsController` (Bảng tin tổng hợp) lẫn `GroupsController.Details` (Bảng tin từng nhóm) đều gọi chung `PostFeedService.GetFeedAsync(...)` để không lặp logic phân trang cursor, đếm bình luận và tổng hợp reaction.
* **`PostAttachmentService` điều phối giao dịch liên tầng:** Khi đăng bài có file, `PostsController` ủy quyền cho `PostAttachmentService` gọi `AttachmentValidator` (kiểm tra magic-byte) -> gọi `IFileStorage` lưu file vật lý -> lưu `Post + Attachment` vào `AppDbContext` (và gọi `IFileStorage.DeleteAsync` bù trừ nếu lỗi SQL).
* **`IGroupAuthorizationService` là chốt chặn tập trung:** Mọi Controller đều hỏi qua service này trước khi đọc/ghi dữ liệu hoặc trả stream file ở `AttachmentsController`, đảm bảo quy tắc membership áp dụng đồng nhất ở mọi cửa ngõ.

---

## 2. Ba cổng tích hợp CRM (`Common/Abstractions/Seams.cs`)

Khi chuyển từ chạy độc lập sang tích hợp vào hệ thống CRM công ty, đồng nghiệp chỉ cần làm việc tại **3 điểm ghép nối** dưới đây mà không phải sửa nghiệp vụ trong `Features/`:

| Interface | Implementation độc lập hiện tại | Phương án cắm vào CRM công ty |
|---|---|---|
| **`ICurrentUser`** *(kèm cột `Users.ExternalIdentityId`)* | `HttpContextCurrentUser`: lấy `Guid UserId` từ ASP.NET Core Identity Cookie cục bộ. | Viết `CrmCurrentUser`: đọc danh tính từ SSO / JWT / Cookie chung của CRM, tra cứu/đồng bộ sang `CommunityUser.ExternalIdentityId` (giữ nguyên toàn bộ khóa ngoại `Guid` nội bộ). |
| **`IFileStorage`** | `LocalDiskFileStorage`: ghi/đọc stream tại `{StorageRoot}/{yyyy}/{MM}/{guid}.bin` ngoài `wwwroot`, tính `SHA-256`. | Viết adapter trỏ sang File Server / NAS / S3 / MinIO của CRM và đổi 1 dòng đăng ký DI trong `Program.cs` (mỗi dòng `Attachments` có lưu `StorageProvider` để phân biệt nguồn). |
| **`IGroupAuthorizationService`** | `GroupAuthorizationService`: kiểm tra trực tiếp bảng `community.GroupMembers` và `DeletedAtUtc`. | Giữ nguyên hoặc bọc thêm decorator nếu CRM yêu cầu kết hợp quyền theo phòng ban / vai trò quản trị của CRM. |
