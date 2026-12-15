# DESIGN_PRINCIPLES.md — Nguyên Tắc & Chuẩn Thiết Kế Giao Diện

> Tài liệu quy chuẩn nguyên tắc thiết kế UI/UX cho dự án **Medical315.InventoryBuffer** (WPF Desktop & Web SPA), đồng thời đóng vai trò là tài liệu tham chiếu chuẩn để các dự án nghiệp vụ khác áp dụng.

---

## Phần 1: 7 Nguyên Tắc Thiết Kế Cốt Lõi

### 1. Khung quen thuộc, Lõi hiện đại *(Familiar Shell, Modern Core)*
* **Nguyên tắc:** Giữ cấu trúc điều hướng kiểu **MS Office Ribbon** (`Title Bar → Ribbon Tabs → Command Toolbar → Workspace → Status Bar`) nhưng sử dụng bảng màu phẳng, bo góc mềm và khoảng trắng hiện đại (hệ màu Slate / Teal).
* **Lý do:** Người dùng vận hành đã quen thuộc với Excel/Office; giữ khung quen thuộc giúp giảm tối đa thời gian làm quen, trong khi ngôn ngữ thiết kế phẳng giúp giao diện sạch và bền dáng.
* **Quy chuẩn áp dụng:**
  * Tab đang chọn nối liền mạch xuống Toolbar (`CornerRadius="6,6,0,0"`, nền trắng `#ffffff`, chữ `#0f766e`).
  * Các nút trên Toolbar gom theo nhóm chức năng, ngăn cách bằng vạch dọc `1px` (`#e2e8f0`) và có nhãn nhóm in hoa `9.5px` (`#94a3b8`) ở đáy.

### 2. Mật độ cao nhưng không ngột ngạt *(High-Density Without Clutter)*
* **Nguyên tắc:** Hiển thị tối đa thông tin trên một màn hình nhưng phân tách bằng **viền mảnh `1px`** và **nền tương phản nhẹ**, tránh đổ bóng nặng (drop shadow) hay trang trí dư thừa.
* **Lý do:** Màn hình nghiệp vụ xử lý hàng nghìn dòng dữ liệu; shadow dày và padding lớn làm giảm số dòng hiển thị và ảnh hưởng hiệu năng render trên Desktop.
* **Quy chuẩn áp dụng:**
  * Nền ứng dụng `#f8fafc`, bề mặt Card/Bảng `#ffffff`, viền `#e2e8f0` (`1px`).
  * `DataGrid` chỉ kẻ đường ngang (`GridLinesVisibility="Horizontal"`), bỏ đường kẻ dọc, dùng nền xen kẽ (`#f8fafc`) với chiều cao dòng `RowHeight="32"`.
  * Input và bộ lọc trên thanh công cụ giữ chiều cao gọn `28px` (trong bảng) / `32px` (trong form popup).

### 3. Màu sắc là Ngữ nghĩa, không phải Trang trí *(Semantic Over Decorative)*
* **Nguyên tắc:** Mọi màu nổi bật đều phải mang một ý nghĩa trạng thái hoặc cấp độ hành động cố định trên toàn hệ thống.
* **Lý do:** Giúp người dùng quét mắt (scan) hàng trăm dòng số liệu trong vài giây để phát hiện bất thường mà không cần đọc từng chữ.
* **Quy chuẩn áp dụng:**
  * **Cặp màu Badge (Chữ đậm + Nền pastel nhạt):** Không đặt chữ màu đậm trực tiếp lên nền trắng khi cảnh báo; luôn dùng cặp chữ đậm + nền pastel để giữ độ dịu mắt.
  * **Phân cấp màu:** Màu Brand (`#0f766e`) dành cho khung điều hướng; màu Primary (`#0284c7`) dành cho nút hành động chính (CTA) và bộ lọc đang kích hoạt; màu Purple (`#7c3aed`) dành cho tác vụ đồng bộ / chế độ đặc biệt (Demo).

### 4. Thống kê đi liền với Hành động *(Actionable Metrics)*
* **Nguyên tắc:** Các thẻ KPI không chỉ để xem số liệu mà phải đóng vai trò là **bộ lọc nhanh (Quick Filter)** tương tác trực tiếp với bảng dữ liệu.
* **Lý do:** Rút ngắn luồng thao tác từ *"Xem cảnh báo → Tìm ô lọc → Chọn điều kiện"* thành **1 cú click duy nhất**.
* **Quy chuẩn áp dụng:** Các thẻ KPI dùng `KpiCardStyle` (`Cursor="Hand"`), khi click sẽ lọc thẳng bảng dữ liệu theo trạng thái tương ứng.

### 5. Phản hồi ngầm, Không chặn thao tác *(Non-Blocking Feedback)*
* **Nguyên tắc:** Tiến trình tải dữ liệu lớn, đồng bộ hoặc trạng thái hệ thống được neo cố định ở **Status Bar đáy màn hình** (`#1e293b`), hạn chế tối đa popup loading che giữa màn hình.
* **Lý do:** Cho phép người dùng tiếp tục quan sát dữ liệu hiện có (đặc biệt khi đổ dữ liệu lũy kế theo từng batch) mà không bị gián đoạn thị giác.
* **Quy chuẩn áp dụng:** Thanh trạng thái tối màu (`#1e293b`), chữ thông báo `#38bdf8` kèm `ProgressBar` mảnh (`Height="6"`, `Width="160"`, `IsIndeterminate="True"`).

### 6. Đồng bộ Token đa nền tảng *(Single Source of Design Truth)*
* **Nguyên tắc:** Cả bản Desktop (`MainWindow.xaml`, `Windows/*.xaml`) và bản Web SPA (`TOOL_IMPORT_TON_KHO_CLOSE.html`) phải dùng chung một bộ **Design Tokens** (mã màu, bo góc, thang kích thước chữ, quy tắc Badge).
* **Lý do:** Đảm bảo tính nhất quán tuyệt đối khi người dùng chuyển đổi giữa Desktop và Web, đồng thời giúp đội ngũ phát triển bảo trì dễ dàng.
* **Quy chuẩn áp dụng:** Gom màu sắc và style dùng chung vào ResourceDictionary (`App.xaml`) đối với WPF và `:root` CSS Variables đối với Web.

### 7. Bảo mật hiển thị theo Vai trò *(Role-Aware UI)*
* **Nguyên tắc:** Giao diện tự động ẩn/che dữ liệu nhạy cảm (Đơn giá vốn, Thành tiền) và nút chức năng đặc quyền dựa trên Role đăng nhập.
* **Lý do:** Giữ giao diện gọn gàng cho đúng đối tượng sử dụng và bảo vệ dữ liệu tài chính nội bộ.
* **Quy chuẩn áp dụng:** Hiển thị Role Badge rõ ràng trên Header (`#0284c7`), che số liệu nhạy cảm bằng `***` đối với tài khoản không thuộc nhóm `Administrator`, `Thu Mua`, `Tài Chính`.

---

## Phần 2: Bảng Quy Chuẩn Design Tokens

### 1. Bảng màu (Color Palette)

| Nhóm | Vai trò | Mã Hex | Áp dụng thực tế |
| :--- | :--- | :--- | :--- |
| **Brand** | Deep Teal | `#0b5c55` | Top Title Bar |
| **Brand** | Brand Teal | `#0f766e` | Ribbon Tab Strip, Tab active text |
| **Brand** | Dark Teal | `#115e59` / `#134e4a` | Nút công cụ trên Ribbon, Pill tài khoản |
| **Brand** | Mint Tint | `#99f6e4` / `#ccfbf1` / `#f0fdfa` | Subtitle, text nút hệ thống, nền thẻ Teal |
| **Action** | Primary Blue | `#0284c7` | Nút CTA chính, Badge Role, Filter active text |
| **Action** | Primary Dark | `#0369a1` | Tiêu đề thẻ nổi bật / Hover |
| **Action** | Primary Tint | `#e0f2fe` / `#f0f9ff` | Nền nút phân hệ, nền Filter đang chọn |
| **Action** | Sky Accent | `#38bdf8` | Viền Filter active, Status bar highlight |
| **Action** | Sync / Demo Purple | `#7c3aed` | Nút đồng bộ dữ liệu, Badge chế độ Demo |
| **Neutral** | App Background | `#f8fafc` | Nền cửa sổ, dòng xen kẽ DataGrid |
| **Neutral** | Card Surface | `#ffffff` | Nền Card, Ribbon Toolbar, DataGrid |
| **Neutral** | Muted Surface | `#f1f5f9` | Nền Segmented Control, trạng thái mặc định |
| **Neutral** | Border | `#e2e8f0` / `#cbd5e1` | Viền Card (`1px`), viền Input/Toolbar |
| **Neutral** | Text Primary | `#0f172a` | Tiêu đề chính |
| **Neutral** | Text Secondary | `#334155` / `#475569` | Nhãn form, text phụ, label bộ lọc |
| **Neutral** | Text Muted | `#64748b` / `#94a3b8` | Mô tả phụ, nhãn nhóm Ribbon (`UPPERCASE`) |
| **Neutral** | Status Bar Dark | `#1e293b` | Thanh trạng thái đáy màn hình |

### 2. Màu ngữ nghĩa cảnh báo tồn kho (Semantic Status)

| Trạng thái | Mã trạng thái | Màu chữ (`Foreground`) | Màu nền (`Background`) |
| :--- | :--- | :--- | :--- |
| **Nguy cấp ($DIO < 20$)** | `HIGH_ALERT` | `#dc2626` | `#fee2e2` |
| **An toàn ($20 \le DIO \le 60$)** | `SAFE` | `#16a34a` | `#dcfce7` |
| **Dư thừa ($DIO > 60$)** | `OVERSTOCK` | `#d97706` | `#fef3c7` |
| **Cận Date ($< 90$ ngày)** | `EXPIRING` | `#7c3aed` | `#f3e8ff` |
| **Mặc định** | `_` | `#475569` | `#f1f5f9` |

### 3. Typography & Kích thước chuẩn

* **Font Family:** `Segoe UI, Inter, Arial` (WPF) · `'Plus Jakarta Sans', sans-serif` (Web SPA).
* **Thang kích thước chữ:**
  * Tiêu đề Dialog / Window: `18px`, `Bold`
  * Thương hiệu Header: `13.5px`, `Bold`
  * Nút chính & Tab: `12.5px – 13px`, `Bold` / `SemiBold`
  * Nhãn Form / Nút phụ: `11.5px – 12px`, `SemiBold`
  * Text phụ / Status Bar / Hint: `11px`, `Regular`
  * Nhãn nhóm Ribbon: `9.5px`, `Bold`, `UPPERCASE`
* **Bo góc (Corner Radius):**
  * Card / Container: `8px` (WPF) / `10px` (Web)
  * Button chính / Phân hệ: `5px – 6px`
  * Nút nhỏ / Segmented Item: `4px`
  * Header Pill: `13px` · Role Badge: `6px` · Ribbon Tab: `6,6,0,0`
* **Kích thước chuẩn:**
  * Cửa sổ chính: `1420 × 870` (`MinWidth: 1100`, `MinHeight: 650`)
  * Ribbon Large Button: `Height: 46px` · Primary Button: `Height: 34–36px`
  * Filter Input / ComboBox: `Height: 28px` (bảng) / `32px` (form)
  * DataGrid Row: `RowHeight: 32px`
