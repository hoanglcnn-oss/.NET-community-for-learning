# LLD — ACT-02: Đăng bài viết trong Nhóm (As-Built)

* **Source of truth:** `PostsController.Create` & `PostAttachmentService.CreatePostAsync`

```plantuml
@startuml
title ACT-02 - Đăng bài viết kèm tùy chọn 1 file đính kèm (As-Built)

skinparam shadowing false

|Thành viên nhóm|
start
if (Đăng từ Bảng tin tổng hợp /Posts?) then (Có)
    :Chọn Group từ danh sách nhóm đang tham gia;
else (Đăng từ trang Nhóm /Groups/{id})
    :Sử dụng GroupId hiện tại;
endif

:Nhập nội dung bài viết (1..5000 ký tự)\nvà chọn tùy chọn tối đa 1 file (<= 10 MB);
:Gửi POST /Posts/Create;

|CrmCommunity.Web|
:Kiểm tra xác thực, FluentValidation\nvà quyền thành viên sống (IsActiveMemberAsync);

if (Không phải thành viên active của Group?) then (Đúng)
    :Trả 403 Forbidden;
    stop
else (Hợp lệ)
endif

if (Có file đính kèm?) then (Có)
    :AttachmentValidator kiểm tra kích thước,\nđuôi file allowlist và magic-bytes (FileSignatures);
    if (File hợp lệ?) then (Không)
        :Từ chối và trả thông báo lỗi ra giao diện\n(Chưa ghi file hay tạo Post);
        stop
    else (Có)
        :IFileStorage lưu stream ra ngoài wwwroot\n({yyyy}/{MM}/{guid}.bin) và tính SHA-256;
    endif
else (Không)
endif

:Thêm Post (+ Attachment Status=Ready nếu có)\nvà gọi db.SaveChangesAsync();

if (Commit SQL thành công?) then (Có)
    :Chuyển hướng về Bảng tin nguồn,\nhiển thị bài viết mới;
    stop
else (Lỗi SQL)
    if (Đã ghi file lên đĩa?) then (Có)
        :Chạy DeleteAsync(StorageKey) xóa file bù trừ\nvà ghi log kèm TraceId;
    else (Không)
    endif
    :Báo lỗi hệ thống (Không để lại bài dở dang hay file mồ côi);
    stop
endif
@enduml
```
