# LLD — ACT-01: Tạo nhóm & Quản lý thành viên (As-Built)

* **Source of truth:** `GroupsController.cs` (`Create`, `AddMember`, `ChangeRole`, `RemoveMember`, `Leave`) & `GroupRolePolicy.cs`

```plantuml
@startuml
title ACT-01 - Tạo nhóm và quản lý thành viên theo vai trò (As-Built)

skinparam shadowing false

|Nhân viên (Active User)|
start
:Mở trang Tạo nhóm (/Groups/Create);
:Nhập Tên nhóm (<= 120 ký tự)\nvà Mô tả tùy chọn (<= 500 ký tự);
:Gửi yêu cầu tạo nhóm (POST /Groups/Create);

|CrmCommunity.Web|
:Kiểm tra xác thực (ICurrentUser)\nvà FluentValidation (CreateGroupViewModelValidator);

if (Dữ liệu hợp lệ?) then (Không)
    :Trả lại form kèm lỗi ModelState;
    stop
else (Có)
    :Tạo bản ghi Group + GroupMember (Role = Owner)\ntrong 1 giao dịch SQL (SaveChangesAsync);
    :Chuyển hướng sang trang nhóm (/Groups/{id});
endif

|Owner / Admin|
if (Quản lý thành viên qua Hộp thoại / Trang Thành viên?) then (Có)
    :Chọn thao tác (Thêm người / Đổi vai trò / Gỡ khỏi nhóm);

    |CrmCommunity.Web|
    :Truy vấn vai trò hiện hành của người thao tác\nvà kiểm tra qua GroupRolePolicy;

    if (Đủ quyền theo RBAC?) then (Không)
        :Trả 403 Forbidden (hoặc báo lỗi nghiệp vụ);
        stop
    else (Có)
        if (Thao tác là Thêm lại người từng bị gỡ?) then (Có)
            :Khôi phục bản ghi GroupMember (RemovedAtUtc = null, Role = Member);
        elseif (Thêm người mới?) then (Có)
            :Tạo bản ghi GroupMember (Role = Member);
        elseif (Owner đổi vai trò Member <-> Admin?) then (Có)
            :Cập nhật GroupMember.Role;
        elseif (Gỡ thành viên khỏi nhóm?) then (Có)
            :Đặt GroupMember.RemovedAtUtc = utcNow\n(Thu hồi quyền truy cập ngay lập tức, giữ nguyên bài cũ);
        endif
        :Lưu thay đổi vào SQL Server;
    endif
else (Không)
endif

stop
@enduml
```
