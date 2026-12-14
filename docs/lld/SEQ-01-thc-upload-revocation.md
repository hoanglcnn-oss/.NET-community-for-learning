# LLD — SEQ-01: Nhất quán Upload (`THC-02`) & Thu hồi quyền tức thì (`THC-01`)

* **Source of truth:** `PostAttachmentService.cs`, `AttachmentValidator.cs`, `AttachmentsController.cs`, `GroupAuthorizationService.cs`

```mermaid
sequenceDiagram
    autonumber
    actor User as Employee Browser
    participant Web as Posts / Attachments Controller
    participant Val as AttachmentValidator
    participant Auth as IGroupAuthorizationService
    participant Disk as IFileStorage (Outside wwwroot)
    participant DB as SQL Server (community)

    rect rgb(240, 248, 255)
    Note over User,DB: Luồng A (THC-02) — Đăng bài kèm file & Xóa bù trừ khi lỗi SQL
    User->>Web: POST /Posts/Create (GroupId, Content, File)
    Web->>Auth: IsActiveMemberAsync(userId, groupId)
    Auth->>DB: SELECT GroupMembers WHERE RemovedAtUtc IS NULL
    alt Không phải thành viên nhóm
        Web-->>User: 403 Forbidden
    else Thành viên hợp lệ
        Web->>Val: Validate(fileName, length <= 10MB, magic-bytes)
        Note right of Val: Chặn .svg/.html, đối chiếu chữ ký nhị phân (FileSignatures)
        Val-->>Web: Valid (SafeFileName, CanonicalContentType)
        Web->>Disk: SaveAsync(stream) -> {yyyy}/{MM}/{guid}.bin + SHA-256
        Disk-->>Web: StoredFileResult(StorageKey)
        Web->>DB: SaveChangesAsync(Post + Attachment[Status=Ready])
        alt Commit SQL thành công
            Web-->>User: 302 Redirect về Feed
        else Lỗi SQL Transaction
            Web->>Disk: DeleteAsync(StorageKey) (Compensating cleanup + Log TraceId)
            Web-->>User: 500 Error (Không để lại file mồ côi)
        end
    end
    end

    rect rgb(255, 245, 238)
    Note over User,DB: Luồng B (THC-01) — Xem/Tải file & Thu hồi quyền ngay lập tức
    User->>Web: GET /Attachments/{id}?inline=true (kèm HttpOnly Cookie)
    Web->>DB: SELECT Attachment WHERE Id = id AND Status = Ready AND Post.DeletedAtUtc IS NULL
    Web->>Auth: CanDownloadAttachmentAsync(userId, id)
    Auth->>DB: Check active GroupMembers (RemovedAtUtc IS NULL)
    alt Đã bị gỡ khỏi nhóm hoặc không có quyền
        Web-->>User: 403 Forbidden (Chặn ngay ở request kế tiếp)
    else Đang là thành viên nhóm
        Web->>Disk: OpenReadAsync(StorageKey)
        Disk-->>Web: FileStream
        Web-->>User: 200 Stream + Cache-Control: private, no-store + X-Content-Type-Options: nosniff
    end
    end
```
