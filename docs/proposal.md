# PROJECT PROPOSAL v0.6

## CRM Community – Internal Social Network Module

**Ngày:** 03/12/2026
**Phiên bản:** 0.6
**Trạng thái:** MVP v1 Completed & Verified (.NET 10, 75/75 Automated Tests)
**Loại dự án:** Product Exploration / Functional Technical Prototype
**Định hướng:** Phát triển độc lập trước, sẵn sàng đánh giá tích hợp CRM sau

---

# 1. Problem Statement

## 1.1. Project Background

Trong quá trình trao đổi định hướng công việc, giám đốc đã gợi ý nghiên cứu và phát triển một module mạng xã hội, có thể xây dựng thành dự án riêng trước khi xem xét tích hợp vào hệ thống CRM của công ty.

Định hướng kỹ thuật được đề cập là sử dụng .NET, đồng thời nghiên cứu cách lưu trữ dữ liệu và file. AI có thể được tận dụng để hỗ trợ quá trình phát triển.

Ý tưởng hiện chưa được chuyển thành bộ yêu cầu nghiệp vụ chính thức. Các yếu tố như nhóm người dùng, chức năng bắt buộc, quy trình tích hợp, thời hạn triển khai và tiêu chí nghiệm thu vẫn cần làm rõ.

Vì vậy, **CRM Community được xác định ở giai đoạn đầu là một dự án khám phá tính khả thi của một hướng chức năng mới cho CRM**, thay vì một sản phẩm đã được phê duyệt để triển khai thực tế.

Mục tiêu của giai đoạn này không phải phát minh một mô hình mạng xã hội mới, mà là nghiên cứu cách những chức năng cộng đồng đã phổ biến có thể được áp dụng phù hợp vào môi trường doanh nghiệp.

## 1.2. Problem Definition

Các nền tảng mạng xã hội và công cụ truyền thông nội bộ cho doanh nghiệp đã tồn tại, tiêu biểu như Workplace from Meta, FPT Place và MISA AMIS Mạng xã hội.

Tuy nhiên, sự tồn tại của những sản phẩm này không đồng nghĩa hệ thống CRM của công ty nhất thiết cần một module tương tự.

Hiện chưa xác minh được:

- CRM đang hỗ trợ những hình thức trao đổi và chia sẻ thông tin nào.
- Nhân viên có nhu cầu tương tác cộng đồng ngay trong CRM hay không.
- Các công cụ đang sử dụng đã đáp ứng tốt nhu cầu này chưa.
- Một module xây dựng riêng có mang lại giá trị đủ lớn so với chi phí phát triển, tích hợp và vận hành hay không.

**Problem Statement:**

Công ty đang xem xét khả năng mở rộng CRM bằng một module mạng xã hội nội bộ, nhưng chưa có đủ thông tin về nhu cầu nghiệp vụ, phạm vi chức năng và tính khả thi kỹ thuật để quyết định hướng triển khai phù hợp.

Dự án đề xuất nghiên cứu mô hình sản phẩm hiện có và xây dựng prototype có giới hạn nhằm kiểm chứng khả năng triển khai, trải nghiệm sử dụng và các ràng buộc kỹ thuật trước khi mở rộng đầu tư.

## 1.3. Reference Product Analysis

### A. FPT Place

**Product Category:** Enterprise Social Network
**Vertical:** Internal Communication & Employee Engagement
**Business Context:** Hệ sinh thái nội bộ FPT

FPT Place được phát triển trong bối cảnh Meta ngừng cung cấp Workplace. FPT cần một nền tảng thay thế để tiếp tục hoạt động truyền thông, kết nối và tương tác nội bộ.

Các khả năng công khai được nghiên cứu bao gồm:

- News Feed và bài đăng.
- Group và quản lý thành viên.
- Bình luận, reaction và chia sẻ nội dung.
- Hình ảnh, video và nội dung đa phương tiện.
- Quản lý, phân phối nội dung và tích hợp hệ sinh thái FPT.

**Động lực nổi bật:** Replacement & Platform Ownership.

**Giá trị tham khảo cho CRM Community:** Mô hình Social-first, tập trung vào cộng đồng, bài đăng và tương tác nhân viên.

Việc lựa chọn FPT Place làm reference do người nghiên cứu chủ động thực hiện, không phải yêu cầu được chỉ định.

### B. MISA AMIS Mạng xã hội

**Product Category:** Enterprise Social Network / Internal Communication
**Vertical:** Enterprise Management & Corporate Communication
**Business Context:** Sản phẩm thuộc hệ sinh thái MISA AMIS

MISA AMIS Mạng xã hội hướng đến việc hỗ trợ truyền thông nội bộ, kết nối nhân viên, chia sẻ thông tin, xây dựng văn hóa doanh nghiệp và liên kết với các ứng dụng quản trị.

Các chức năng được mô tả trong tài liệu công khai gồm:

- News Feed, Tin tức và Chia sẻ.
- Group công khai/riêng tư và quản lý thành viên.
- Phê duyệt thành viên hoặc bài đăng.
- Comment, reaction và bình chọn.
- Đính kèm tài liệu.
- Phân phối nội dung theo phạm vi tổ chức.
- Sáng kiến và các hoạt động truyền thông nội bộ.
- Tích hợp với những ứng dụng nghiệp vụ của AMIS.

Một trường hợp sử dụng đáng chú ý là việc nhân viên có thể tạo thông tin cơ hội kinh doanh từ mạng xã hội để nhân viên kinh doanh tiếp tục xử lý.

**Động lực nổi bật theo định vị công khai:** Communication, Engagement & Business Integration.

Chưa xác minh được quyết định nội bộ ban đầu dẫn đến việc MISA phát triển riêng module này.

**Giá trị tham khảo cho CRM Community:** Business workflow, content governance, tổ chức người dùng và cách liên kết hoạt động xã hội với nghiệp vụ doanh nghiệp.

### C. Comparative Analysis

| Tiêu chí| FPT Place| MISA AMIS| CRM Community|
|---|---|---|---|
| Động lực | Thay thế Workplace | Truyền thông và kết nối nghiệp vụ | Khám phá hướng chức năng mới |
| Bối cảnh | Nội bộ FPT | Hệ sinh thái quản trị doanh nghiệp| CRM của công ty |
| Trọng tâm tham khảo | Social Interaction | Communication & Workflow | Social Module + Integration Potential |
| Nhu cầu đã xác định | Có nhu cầu thay thế | Có các bài toán được nhà cung cấp công bố | Chưa khảo sát |
| Mục tiêu triển khai | Nền tảng vận hành thực tế | Sản phẩm thương mại và nội bộ | Prototype trước, đánh giá sau |

Các động lực trên phục vụ phân tích sản phẩm, không khẳng định toàn bộ quyết định chiến lược nội bộ của từng doanh nghiệp.

**Nhận định:** CRM Community không cần khác biệt ở những thao tác mạng xã hội cơ bản. Giá trị tiềm năng nằm ở khả năng bổ sung những hình thức tương tác phù hợp vào hệ sinh thái CRM, nếu nhu cầu thực tế được xác nhận.

## 1.4. Initial Product Hypothesis

Giả thuyết cần kiểm chứng:

> Một module mạng xã hội nội bộ quy mô phù hợp có thể tạo thêm không gian trao đổi, chia sẻ kiến thức và tương tác giữa nhân viên, đồng thời mở ra khả năng liên kết các hoạt động này với nghiệp vụ CRM.

Đây là **giả thuyết sản phẩm**, không phải kết luận từ khảo sát người dùng.

Đối tượng sử dụng dự kiến là nhân viên, người quản trị nhóm và người quản trị hệ thống. Quy mô khoảng 100+ nhân viên chỉ là thông tin tham chiếu ban đầu, chưa phải thông số thiết kế được phê duyệt.

---

# 2. Proposed Solution

## 2.1. Solution Overview

Đề xuất phát triển **CRM Community**, một ứng dụng web mạng xã hội nội bộ được xây dựng độc lập trong giai đoạn đầu.

Sản phẩm cho phép nhân viên tham gia cộng đồng theo nhóm, chia sẻ nội dung, theo dõi bảng tin và tương tác thông qua bình luận, reaction và tài liệu đính kèm.

CRM Community hướng đến khả năng trở thành một module trong hệ sinh thái CRM, có thể tận dụng danh tính người dùng, cơ cấu tổ chức và dữ liệu nghiệp vụ khi điều kiện tích hợp được xác định.

## 2.2. Product Vision & Module Composition

**Product Category:** Enterprise Social Network.

**Vertical:** Enterprise Internal Operations & Communication.

**Business Pattern:** Module phục vụ hệ sinh thái CRM của doanh nghiệp; chưa xác định mô hình thương mại độc lập.

| Domain | Capability | Classification |
|---|---|---|
| Group & Membership | Tổ chức cộng đồng, quản lý thành viên và vai trò | Core |
| Post Management | Tạo, quản lý và chia sẻ nội dung | Core |
| News Feed | Theo dõi nội dung và hoạt động cộng đồng | Core |
| Social Interaction | Bình luận và reaction; chia sẻ lại bài viết thuộc phạm vi tương lai | Core |
| File & Media | Đính kèm, lưu trữ và truy cập tài liệu | Supporting |
| Identity & Authorization | Xác định danh tính và kiểm soát quyền | Foundational |
| Moderation & Governance | Quản trị nhóm và nội dung cơ bản; quản trị nâng cao thuộc phạm vi tương lai | Supporting |
| Search & Notification | Tra cứu và thông báo hoạt động | Supporting / Future |
| CRM Integration | Kết nối danh tính, tổ chức và nghiệp vụ CRM | Future |
| AI Features | Hỗ trợ và nâng cao trải nghiệm nội dung | Optional / Future |

Các Core Domain tạo nên trải nghiệm mạng xã hội; Supporting và Foundational Domain hỗ trợ trải nghiệm đó hoạt động đúng trong môi trường doanh nghiệp.

Product Vision mô tả hướng phát triển tổng thể. Phạm vi prototype được giới hạn tại mục 3.

Giá trị tiềm năng của CRM Community không nằm ở việc tạo ra các chức năng mạng xã hội mới, mà ở khả năng áp dụng những chức năng này phù hợp với môi trường và nghiệp vụ CRM của công ty.

## 2.3. Primary User Experience

Trải nghiệm sản phẩm tập trung vào hai nhóm hoạt động:

**Employee Experience**

- Theo dõi Bảng tin tổng hợp từ các nhóm có quyền truy cập hoặc Bảng tin của từng nhóm.
- Xem danh sách nhóm tham gia và nhóm quản trị; tìm kiếm theo tên nhóm.
- Đăng bài chia sẻ thông tin, kiến thức hoặc tài liệu.
- Bình luận và reaction trên nội dung của đồng nghiệp.

**Group Administration**

- Tạo nhóm phục vụ các mục đích cộng đồng và thiết lập thông tin nhóm.
- Quản lý thành viên và vai trò Owner/Admin/Member theo quyền.
- Quản lý nội dung trong phạm vi phụ trách.

**Illustrative Use Case:**

Một nhóm nhân viên chia sẻ kinh nghiệm chăm sóc khách hàng, đăng tài liệu hướng dẫn và cùng thảo luận cách xử lý các tình huống nghiệp vụ.

## 2.4. Preliminary Technical Approach

Interactive Prototype v1.0 hiện là wireframe tích hợp bằng HTML/CSS/JavaScript với dữ liệu giả lập, phục vụ review trải nghiệm. Đây không phải lựa chọn kiến trúc frontend production hoặc bằng chứng backend .NET đã hoạt động. Các phương án dưới đây tiếp tục là đề xuất cho giai đoạn phát triển kỹ thuật.

### A. Technology & Architecture

| Thành phần | Phương án triển khai MVP v1 | Trạng thái |
|---|---|---|
| Backend | ASP.NET Core (.NET 10) | Locked (MVP v1) |
| Frontend | MVC + Razor Views + Bootstrap 5 | Locked (MVP v1) |
| Database | SQL Server 2022 (schema riêng `community`) | Locked (MVP v1) |
| Database Access | EF Core 10 | Locked (MVP v1) |
| Architecture | Single-Project Modular Structure (Feature Folders + 3 Integration Seams) | Locked (MVP v1) |
| Authentication | ASP.NET Core Identity + HttpOnly Cookie | Locked (MVP v1) |
| File Storage | Local Private Binary Storage ngoài `wwwroot` (`IFileStorage`) | Locked (MVP v1) |
| Deployment | Môi trường prototype độc lập (Docker SQL Server + GitHub CI) | Locked (MVP v1) |
| AI Development | Hỗ trợ phát triển code, test và tài liệu có review | Active |

Modular Monolith được ưu tiên nhằm duy trì một đơn vị triển khai, đồng thời phân định trách nhiệm giữa các module nghiệp vụ và tránh độ phức tạp không cần thiết của distributed systems.

Các lựa chọn cụ thể cần được đối chiếu với convention, hạ tầng và kiến trúc CRM. Không giả định CRM có cùng cấu trúc với HUIT Admin.

### B. Technical Hard Cores

#### THC-01. Dynamic Group-based Authorization

**Problem:** Quyền truy cập Post, Comment và Attachment phụ thuộc vào membership, vai trò, quyền tác giả và trạng thái nội dung hiện hành.

**Example:** Một nhân viên bị loại khỏi Group nhưng vẫn giữ đường dẫn đến bài viết hoặc file đã đăng trước đó.

**Impact:** Nếu kiểm tra quyền không nhất quán, người dùng có thể tiếp tục truy cập nội dung riêng tư trái với chính sách của Group.

**Preliminary Approach:** Resource-based authorization, kiểm tra current membership tại backend và áp dụng nhất quán quyền truy cập giữa nội dung cha và các tài nguyên liên quan.

#### THC-02. Post–Attachment Lifecycle & Consistency

**Problem:** Cần bảo đảm tính nhất quán giữa Post, metadata và binary file, đặc biệt khi sử dụng các hệ thống lưu trữ độc lập.

**Example:** Database đã lưu Post và metadata nhưng thao tác lưu binary thất bại.

**Impact:** Post có thể tham chiếu đến file không tồn tại, báo thành công sai hoặc tạo dữ liệu dư thừa không được quản lý.

**Preliminary Approach:** Đánh giá storage provider, kiểm soát điều kiện publish, kiểm tra file upload và xác định transaction boundary, cleanup hoặc recovery phù hợp.

Chi tiết các workflow, authorization policy, state coordination và failure scenarios được phân tích trong **Cross-domain Workflow Consolidation v0.2**.

### C. CRM Integration Consideration

Prototype được phát triển độc lập nhưng cần giữ ranh giới module và hạn chế phụ thuộc cứng vào mô hình tài khoản, dữ liệu hoặc hạ tầng thử nghiệm.

Khả năng tích hợp sẽ được đánh giá dựa trên identity model, data ownership, API và các convention thực tế của CRM.

---

# 3. Scope of Work

## 3.1. Functional Prototype Scope

Phạm vi dưới đây là đề xuất cho Functional Prototype bằng .NET, được làm rõ thông qua Interactive Prototype v1.0. Các hành vi đã minh họa bằng wireframe không mặc nhiên là yêu cầu nghiệp vụ được phê duyệt.

| Capability | Phạm vi ban đầu | Priority |
|---|---|---|
| Identity & Authorization | Xác thực và kiểm soát quyền truy cập | Must |
| Group & Membership | Tạo nhóm, xem danh sách nhóm, quản lý thành viên và vai trò Owner/Admin/Member | Must |
| Group Presentation | Mô tả, hiển thị header mặc định theo nhóm; tìm kiếm nhóm theo tên | Should |
| Post | Tạo và xem bài văn bản trong nhóm | Must |
| Feed | Bảng tin tổng hợp từ các nhóm được phép truy cập và bảng tin từng nhóm; sắp xếp mới nhất trước, tải nội dung theo đợt (composite cursor) | Must |
| Comment | Tạo và xem bình luận một cấp trong Post Detail (trang riêng hoặc modal); tải thêm bình luận | Must |
| Attachment | Đính kèm và tải/xem một file theo quyền truy cập | Must |
| Reaction | Thả/đổi/gỡ Multi-Reaction (6 loại cảm xúc) trên cả Bài viết và Bình luận, tổng hợp số lượt theo từng loại | Should |
| Content Management | Chỉnh sửa bài viết/bình luận của mình; xóa mềm nội dung theo quyền tác giả hoặc quyền quản trị nhóm | Should |

Group, Post, Feed và Comment tạo thành trải nghiệm cộng đồng cơ bản. Identity & Authorization bảo đảm phạm vi truy cập, trong khi Attachment phục vụ cả trải nghiệm chia sẻ nội dung và mục tiêu nghiên cứu lưu trữ file.

Reaction và Content Management giúp hoàn thiện trải nghiệm sử dụng nhưng không phải điều kiện để hình thành luồng tương tác đầu tiên.

**Proposed Business Rules cần xác nhận trong review:**

- Mỗi nhóm có một Owner; người tạo nhóm trở thành Owner. Thành viên được thêm vào nhóm qua chức năng Quản lý thành viên có vai trò mặc định là Member.
- Owner quản lý Admin và Member; Admin quản lý Member. Không xóa Owner hoặc chuyển quyền sở hữu trong phạm vi hiện tại.
- Mọi nhân viên đang hoạt động (`IsActive`) được phép tạo nhóm. Quyền truy cập bài viết, bình luận và file phụ thuộc vào membership hiện hành và trạng thái nội dung.
- Mỗi bài viết thuộc đúng một nhóm. Bảng tin tổng hợp chỉ là cách hiển thị bài viết từ các nhóm có quyền truy cập, không phải cơ chế đăng bài toàn công ty độc lập với nhóm.
- Tác giả được chỉnh sửa nội dung của mình khi còn quyền truy cập; Owner/Admin có thể xóa mềm nội dung trong nhóm theo chính sách quản trị, không được sửa thay tác giả.
- Mỗi bài viết có tối đa một file đính kèm (`<= 10 MB`); bình luận không có cấp trả lời lồng nhau; reaction hỗ trợ 6 loại (`Like`, `Love`, `Haha`, `Wow`, `Sad`, `Angry`) cho cả bài viết và bình luận (tối đa 1 reaction mỗi người trên mỗi mục).

Mức ưu tiên được sử dụng làm cơ sở xác định backlog sau review. Việc bổ sung thành viên ban đầu, Bảng tin tổng hợp và các thao tác quản trị là đề xuất được làm rõ qua wireframe và đưa vào phạm vi triển khai MVP v1.

## 3.2. Development Roadmap

Giai đoạn Research & Planning đã có Interactive Prototype v1.0 để minh họa luồng chức năng. Prototype đã qua review nội bộ bởi người nghiên cứu; chưa được stakeholder phê duyệt. Roadmap sau đây dành cho giai đoạn phát triển kỹ thuật tiếp theo, chưa phải tiến độ triển khai .NET đã hoàn thành.

| Stage | Focus | Expected Outcome |
|---|---|---|
| 0. Technical Preparation | Stack, convention, authentication, storage spike | Xác định hướng kỹ thuật và môi trường phát triển |
| 1. Community Foundation | Identity, Group, Membership | Người dùng có thể truy cập và quản lý cộng đồng theo quyền |
| 2. Content Experience | Post, Feed | Thành viên có thể đăng và theo dõi nội dung |
| 3. Social Interaction | Comment, Reaction | Thành viên có thể trao đổi và tương tác |
| 4. File Sharing | Attachment, upload/download | Thành viên có thể chia sẻ tài liệu theo quyền |
| 5. Prototype Validation | End-to-end validation, demo, feedback | Đánh giá kết quả và xác định hướng phát triển tiếp theo |

Authorization, kiểm thử, xử lý lỗi và quản lý chất lượng được thực hiện xuyên suốt các giai đoạn.

Roadmap thể hiện trình tự phát triển, không tương đương với Sprint Plan. Việc phân bổ user story và task vào từng sprint được thực hiện thông qua Product Backlog & WBS sau khi phạm vi được thống nhất.

## 3.3. Out of Scope

Các chức năng chưa thuộc phạm vi prototype ban đầu:

- Personal Post, Company-wide Publication độc lập với Group và phân phối nội dung nâng cao. Bảng tin tổng hợp các nhóm được phép truy cập không thuộc phần loại trừ này.
- Public Group, Join Approval, liên kết mời tham gia, chuyển quyền Owner và phân quyền theo phòng ban.
- Tìm kiếm nội dung toàn hệ thống, Notification và Moderation nâng cao (tìm kiếm nhóm/thành viên cơ bản vẫn thuộc phạm vi đề xuất).
- Share/repost, bình luận lồng nhau dạng Thread, chọn thành viên ban đầu ngay trong form tạo nhóm, đổi thứ tự sắp xếp bình luận và đính kèm nhiều file trên một bài viết.
- Tải lên và thay đổi ảnh bìa tùy chỉnh cho Group, tạo biến thể/thumbnail ảnh phía server (sử dụng hiển thị mặc định và ảnh gốc giới hạn dung lượng ở MVP v1).
- Livestream, Story, chat realtime và mobile native.
- Video dung lượng lớn và thuật toán gợi ý nội dung.
- AI features trong sản phẩm và đăng bài lên mạng xã hội bên ngoài.
- Production CRM Integration, migration và hạ tầng production quy mô lớn.

Các chức năng trên có thể được xem xét trong những giai đoạn phát triển tiếp theo.

## 3.4. Project Deliverables

Dự án áp dụng khung quản lý deliverables D01–D05 từ PRJ Sprint Kit, điều chỉnh phù hợp với phạm vi và môi trường phát triển nội bộ.

| ID | Deliverable | Nội dung chính |
|---|---|---|
| D01 | Project Proposal | Bối cảnh, giải pháp, phạm vi và hướng tiếp cận kỹ thuật |
| D02 | Product Backlog & WBS | User stories, acceptance criteria, tasks, kế hoạch và tiến độ |
| D03 | Requirement & Design Documents | Business requirements, UX, database design, HLD và LLD |
| D04 | Source Code | Source code, kiểm thử và hướng dẫn chạy |
| D05 | Final Presentation & Demo | Kết quả triển khai, demo, hạn chế và hướng phát triển |

Các tài liệu Reference Research, Cross-domain Workflow và Open Questions & Decisions được giữ làm đầu vào nghiên cứu cho D01, D02 và D03, không mặc nhiên là đặc tả hiện hành.

Bộ tài liệu Research & Planning Review hiện tại gồm Proposal v0.4, Use Case Diagram, Activity Diagrams và Interactive Prototype v1.0. Các diagram cần được đồng bộ với phạm vi đề xuất trước review. Wireframe HTML đã hoàn thành review nội bộ, là tài liệu tham chiếu trải nghiệm, không thay thế D04 của giai đoạn phát triển kỹ thuật.

D02, D03 và D04 được cập nhật theo phạm vi phát triển của từng sprint. Kết quả thực hiện được ghi nhận thông qua backlog snapshot, phiên bản source code và Sprint Review Record.

## 3.5. Prototype Validation

Việc kiểm chứng được phân biệt thành hai mức: Interactive Prototype (minh họa UX và luồng nghiệp vụ bằng mock state) và Functional Prototype (triển khai kỹ thuật bằng .NET).

| Evaluation Area | Validation Criteria |
|---|---|
| User Experience | Trình diễn luồng tạo nhóm, quản lý thành viên, đăng bài, theo dõi bảng tin và tương tác; kiểm tra điều hướng, đồng bộ mock state và trải nghiệm |
| Technical Feasibility | Các chức năng thuộc phạm vi prototype hoạt động bằng .NET; quyền truy cập và tính nhất quán Post–Attachment được kiểm chứng |
| Integration Potential | Nhận diện được các thành phần cần khảo sát, tái sử dụng hoặc điều chỉnh khi xem xét tích hợp CRM |

**Trạng thái kiểm chứng tại ngày 03/12/2026:**

| Evaluation Area | Status |
|---|---|
| User Experience | Đã đồng bộ giao diện `.NET 10` Razor/Bootstrap 5 theo bố cục wireframe (sidebar nhóm, trang nhóm, hộp thoại thành viên, modal chi tiết bài viết, thanh Multi-Reaction). Sẵn sàng demo stakeholder. |
| Technical Feasibility | Đã hoàn thành Functional Prototype `.NET 10` + SQL Server (`community` schema) + `LocalDiskFileStorage`; vượt qua **75/75 bài kiểm thử tự động** (bao gồm Integration Test trên SQL Server thật kiểm chứng `THC-01` thu hồi quyền `403` tức thì và `THC-02` xóa file bù trừ khi lỗi DB). |
| Integration Potential | Đã thiết lập sẵn 3 cổng tách biệt (`ICurrentUser` + `ExternalIdentityId`, `IFileStorage`, `IGroupAuthorizationService`) và tách riêng SQL schema `community`; sẵn sàng đối chiếu convention thực tế cùng đội ngũ CRM. |

Kết quả kiểm chứng tiếp theo được thể hiện thông qua functional prototype demo, test evidence, phản hồi người dùng thử nghiệm và khảo sát CRM khi có điều kiện.

Acceptance Criteria chi tiết được xác định theo từng user story trong D02 và Requirement Documents thuộc D03.

Prototype hoạt động thành công là bằng chứng về khả năng triển khai, chưa đủ để kết luận giá trị kinh doanh hoặc nhu cầu sử dụng thực tế.

## 3.6. Constraints, Assumptions & Risks

### Constraints

- Định hướng phát triển bằng .NET.
- Xây dựng và kiểm chứng prototype độc lập trước khi xem xét tích hợp CRM.
- Giới hạn phạm vi theo mục tiêu nghiên cứu và thử nghiệm.

### Working Assumptions

- Đối tượng sử dụng chính là nhân viên nội bộ.
- Quy mô tham chiếu ban đầu khoảng 100+ nhân viên.
- Group là ngữ cảnh chính để tổ chức và chia sẻ nội dung.
- Interactive Prototype sử dụng dữ liệu giả lập trong bộ nhớ để minh họa luồng nghiệp vụ; không cung cấp ranh giới bảo mật, lưu trữ bền vững hoặc xác thực thực tế.

### Key Risks

| Risk | Mitigation |
|---|---|
| Giả thuyết sản phẩm không phù hợp nhu cầu thực tế | Thu thập phản hồi từ người dùng và người phụ trách nghiệp vụ |
| Phạm vi mở rộng quá sớm | Quản lý ưu tiên và scope change thông qua D02 |
| Giải pháp kỹ thuật không phù hợp CRM | Khảo sát convention và thực hiện technical spike |
| Thiếu nhất quán dữ liệu hoặc quyền truy cập | Kiểm thử các tình huống xuyên domain và lỗi quan trọng |
| Kỳ vọng nhầm lẫn giữa wireframe, functional prototype và production | Phân biệt kết quả UAT nội bộ với kiểm chứng kỹ thuật và phê duyệt nghiệp vụ |

Các quyết định nghiệp vụ và kỹ thuật chưa được xác nhận được quản lý trong Open Questions & Decisions Summary.

Timeline, nguồn lực và kế hoạch sprint được xác định trong giai đoạn lập kế hoạch chi tiết.

**Không chốt timeline, ngân sách hoặc production commitment trước khi thống nhất yêu cầu và nguồn lực.**

---

## Research References

### Product References

**FPT Place**

- FPT Place – Reference Product Research.
- [Báo Chúng ta: FPT chuyển sang kênh nội bộ Made by FPT](https://chungta.vn/cong-nghe/tu-hom-nay-nguoi-fpt-chuyen-sang-su-dung-kenh-noi-bo-made-by-fpt-1140160.html)

**MISA AMIS Mạng xã hội**

- MISA AMIS – Reference Product Research v0.1.
- [MISA AMIS Mạng xã hội – Product Overview](https://amis.misa.vn/amis-mang-xa-hoi-doanh-nghiep/)
- [MISA AMIS – Hướng dẫn sử dụng mạng xã hội](https://amis.misa.vn/126647/huong-dan-su-dung-amis-mang-xa-hoi/)
- [MISA Help – Tạo nhóm](https://helpamis.misa.vn/amis-mxh/kb/tao-nhom-tren-mang-xa-hoi-doanh-nghiep/)
- [MISA Help – Phê duyệt bài viết](https://helpamis.misa.vn/amis-mxh/kb/phe-duyet-bai-viet/)

### Internal Research Documents

- Group Management Research v0.2.
- Post Management Research v0.1.
- File Attachment & Storage Research v0.1.
- Cross-domain Workflow Consolidation v0.1.

Các nguồn trên hỗ trợ phân tích sản phẩm và luồng nghiệp vụ; không xác minh được kiến trúc nội bộ của FPT Place hoặc MISA AMIS.

---

**Document Status: Proposal v0.6 – MVP v1 Completed & Ready for Demo**

*Đây là tài liệu đề xuất độc lập. Những chức năng, quy tắc và phương án kỹ thuật chưa được xác nhận đều được trình bày như giả thuyết hoặc lựa chọn đề xuất, không phải chỉ đạo hay yêu cầu đã chốt của công ty.*
