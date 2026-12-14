# D03 — Database Design & ERD

* **Source of truth:** `src/CrmCommunity.Web/Data/AppDbContext.cs`
* **Engine & Schema:** SQL Server 2022, dedicated schema `community` (tách biệt với `dbo` của hệ thống CRM khi tích hợp chung instance).
* **Migrations:** `InitialCreate`, `AddCommentReactions`, `RenamePostLikesToPostReactions`.

---

## 1. Entity Relationship Diagram (Domain Tables)

```mermaid
erDiagram
    Users ||--o{ Groups : "creates (CreatedByUserId)"
    Users ||--o{ GroupMembers : "joins"
    Groups ||--o{ GroupMembers : "has"
    Groups ||--o{ Posts : "contains"
    Users ||--o{ Posts : "authors"
    Posts ||--o{ Comments : "has"
    Users ||--o{ Comments : "authors"
    Posts ||--o{ PostReactions : "receives"
    Users ||--o{ PostReactions : "reacts"
    Comments ||--o{ CommentReactions : "receives"
    Users ||--o{ CommentReactions : "reacts"
    Posts ||--o{ Attachments : "has (v1 max 1)"
    Users ||--o{ Attachments : "uploads"

    Users {
        uniqueidentifier Id PK
        nvarchar Email "Unique (Identity)"
        nvarchar DisplayName "max 120"
        nvarchar Department "max 100, nullable"
        nvarchar ExternalIdentityId "UK filtered IS NOT NULL"
        bit IsActive "Default true"
        datetimeoffset CreatedAtUtc
    }

    Groups {
        uniqueidentifier Id PK
        nvarchar Name "max 120"
        nvarchar Description "max 500, nullable"
        uniqueidentifier CreatedByUserId FK
        datetimeoffset CreatedAtUtc
        datetimeoffset DeletedAtUtc "Soft delete"
        uniqueidentifier DeletedByUserId "nullable"
    }

    GroupMembers {
        uniqueidentifier Id PK
        uniqueidentifier GroupId FK
        uniqueidentifier UserId FK
        int Role "0=Member, 1=Admin, 2=Owner"
        datetimeoffset JoinedAtUtc
        datetimeoffset RemovedAtUtc "Soft remove"
    }

    Posts {
        uniqueidentifier Id PK
        uniqueidentifier GroupId FK
        uniqueidentifier AuthorUserId FK
        nvarchar Content "max 5000"
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc "nullable"
        datetimeoffset DeletedAtUtc "Soft delete"
        uniqueidentifier DeletedByUserId "nullable"
    }

    Comments {
        uniqueidentifier Id PK
        uniqueidentifier PostId FK
        uniqueidentifier AuthorUserId FK
        nvarchar Content "max 1000"
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc "nullable"
        datetimeoffset DeletedAtUtc "Soft delete"
        uniqueidentifier DeletedByUserId "nullable"
    }

    PostReactions {
        uniqueidentifier PostId PK,FK
        uniqueidentifier UserId PK,FK
        nvarchar ReactionType "CHECK 6 types"
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc "nullable"
    }

    CommentReactions {
        uniqueidentifier CommentId PK,FK
        uniqueidentifier UserId PK,FK
        nvarchar ReactionType "CHECK 6 types"
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc "nullable"
    }

    Attachments {
        uniqueidentifier Id PK
        uniqueidentifier PostId FK
        uniqueidentifier UploadedByUserId FK
        nvarchar OriginalFileName "max 255"
        nvarchar ContentType "max 128"
        bigint SizeBytes
        nvarchar Sha256Hash "max 64"
        nvarchar StorageProvider "default Local"
        nvarchar StorageKey UK "max 260, opaque GUID path"
        int Status "0=Pending, 1=Ready, 2=Deleted"
        datetimeoffset CreatedAtUtc
        datetimeoffset DeletedAtUtc "Soft delete"
        uniqueidentifier DeletedByUserId "nullable"
    }
```

*(Ghi chú: ASP.NET Core Identity tự quản lý thêm các bảng phụ `AspNetRoles`, `AspNetUserRoles`, `AspNetUserClaims`, `AspNetUserLogins`, `AspNetUserTokens`, `AspNetRoleClaims` cùng nằm trong schema `community`; các bảng domain không phụ thuộc trực tiếp vào chúng).*

---

## 2. Constraints, Indexes & Delete Strategy

| Hạng mục | Cơ chế trong SQL Server / EF Core | Lý do kỹ thuật |
|---|---|---|
| **Schema tách biệt** | `builder.HasDefaultSchema("community")` | Ghép chung SQL Server instance với CRM (`dbo`) mà không trùng tên bảng `Users` / `Attachments`. |
| **Toàn bộ FK dùng `Restrict`** | `DeleteBehavior.Restrict` | Tránh lỗi *multiple cascade paths* của SQL Server và khớp với chính sách Soft Delete. |
| **Filtered Unique Index** | `Users(ExternalIdentityId) WHERE IS NOT NULL` và `GroupMembers(GroupId, UserId) WHERE RemovedAtUtc IS NULL` | SQL Server coi `NULL` là giá trị trùng nếu dùng `UNIQUE` thường; filter giúp nhiều user cục bộ có `ExternalIdentityId = NULL` và cho phép thêm lại thành viên từng bị gỡ khỏi nhóm. |
| **Composite Cursor Indexes** | `Posts(GroupId, CreatedAtUtc DESC, Id DESC)` và `Posts(CreatedAtUtc DESC, Id DESC)` (`WHERE DeletedAtUtc IS NULL`) | Phục vụ truy vấn Fan-out on Read và phân trang keyset `(CreatedAtUtc, Id)` ổn định, không trùng/nhảy bài. |
| **Soft Delete vs Hard Delete** | **Soft Delete:** `Groups`, `Posts`, `Comments`, `Attachments` (`HasQueryFilter`). **Hard Delete:** `PostReactions`, `CommentReactions`. **Flag:** `Users.IsActive` (không filter). | Reaction xóa cứng để toggle/đổi loại không vướng khóa chính ghép; `Users` không filter để bài viết cũ của nhân sự nghỉ việc vẫn giữ tên tác giả. |
| **Reaction CHECK Constraint** | `CK_PostReactions_ReactionType` và `CK_CommentReactions_ReactionType` | Khóa cứng 6 giá trị hợp lệ (`Like`, `Love`, `Haha`, `Wow`, `Sad`, `Angry`) ở tầng DB. |
