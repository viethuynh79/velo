# Velo — Native Windows 11 Zalo Client (Telegram Desktop UX)

<p align="center">
  <img src="src/Olaz.App/Resources/Velo/VeloIcon.png" width="96" height="96" alt="Velo Icon" />
</p>

**Velo** là ứng dụng Zalo native cho **Windows 11** xây dựng bằng **C# / .NET 9 / WinUI 3 + WebView2**, lấy cảm hứng kiến trúc runtime từ [qnguyen3/zalo-swift-re](https://github.com/qnguyen3/zalo-swift-re) (Olaz) nhưng được thiết kế lại hoàn toàn giao diện theo phong cách **Telegram Desktop** — tối giản, mật độ gọn, sắc nét, mượt mà và phân loại hội thoại thông minh bằng **Chat Folders**.

---

## Tính năng nổi bật

### Giao diện & Trải nghiệm phong cách Telegram Desktop
- **Thanh Thư mục trò chuyện (Folder Rail)** ở cạnh trái với bộ đếm chưa đọc tách biệt giữa hội thoại bật/tắt thông báo, thanh chỉ báo trạng thái đang chọn và **Menu Hamburger** gọn gàng.
- **Phân loại trò chuyện thông minh (`ChatFolderStore`)**:
  - Thư mục dựng sẵn: **Tất cả**, **Cá nhân (1-1)**, **Nhóm**, **Chưa đọc**, **Khác (Lưu trữ)** và hộp **Tin nhắn từ người lạ**.
  - Tự động hiển thị toàn bộ **Nhãn phân loại Zalo** với màu nhãn thực tế.
  - Hỗ trợ **tạo / chỉnh sửa / xóa Thư mục tùy chỉnh** (lưu bền vững trong `olaz-folders.json`): lọc theo loại chat, chỉ chưa đọc, loại trừ tắt thông báo, kết hợp nhãn Zalo hoặc ghim riêng từng hội thoại.
- **Bong bóng tin nhắn gom nhóm chuẩn Telegram**:
  - Gom cụm tin nhắn liên tiếp cùng người gửi (trong 5 phút), tự điều chỉnh bo góc, màu tên người gửi theo peer, avatar tròn hiển thị cuối cụm trong nhóm chat.
  - Dấu thời gian & trạng thái tick gọn (`✓`, `✓✓`), hiển thị chồng tinh tế trên ảnh/video.
  - **Thanh thao tác nhanh khi rê chuột** (`❤️` · `↩ Trả lời` · `⋯ Menu`), **nhấn đúp để trả lời**, nút **cuộn xuống đáy (`↓`)**.
  - **Ngăn Thông tin & Kho lưu trữ** bên phải với lưới ảnh 3 cột, danh sách tệp và liên kết.
- **Chế độ Telegram Day & Night** chuyển đổi 1 chạm, hỗ trợ Windows 11 **Mica Alt / Mica / Desktop Acrylic**.
- **Phím tắt nhanh**:
  - `Ctrl + K`: Chuyển nhanh hội thoại (Quick Switcher có avatar).
  - `Ctrl + F`: Tập trung ô tìm kiếm hội thoại.
  - `Ctrl + 1` … `Ctrl + 9`: Chuyển nhanh giữa các thư mục trò chuyện.

### Lõi Zalo chính thức & Bảo mật
- Chạy nguyên bản Zalo PC renderer (`app.asar` có chữ ký số **VNG GROUP JSC** đã cài sẵn trên máy, xác thực qua `WinVerifyTrust`) trong WebView2 ẩn — giữ nguyên giao thức, mã hóa E2EE và không can thiệp vào dữ liệu Zalo PC chính chủ (`%APPDATA%\ZaloData` / `%LOCALAPPDATA%\ZaloPC`).
- **Native SQLite DAL** qua `SQLitePCL.raw` (WAL mode, hỗ trợ chuẩn tham số `?1`, `?2`, `?`), hỗ trợ **Đồng bộ tin nhắn từ điện thoại** đầy đủ.
- Lưu cookie & khóa bảo mật bằng **Windows DPAPI** (`ProtectedData`, `CurrentUser`) trong thư mục cô lập `%LOCALAPPDATA%\Velo\`.
- Đầy đủ tính năng: gửi/nhận tin nhắn, trích dẫn, thả cảm xúc, sticker, ảnh/video/tệp, `@mention`, thu hồi/xóa có hoàn tác, ghim tin nhắn, nhắc hẹn, Danh bạ, kết bạn qua SĐT, Cloud của tôi & zCloud.

---

## Yêu cầu & Cách chạy

### Yêu cầu
- **Windows 11** (hoặc Windows 10 19041+ x64) với Microsoft Edge WebView2 Runtime.
- **.NET 9 SDK** (`dotnet --version` >= 9.0).
- Đã cài sẵn **Zalo PC** chính thức trên máy (Velo tự động phát hiện và xác thực chữ ký VNG).

### Build & Chạy nhanh
```powershell
.\run.ps1
```

Hoặc build/test thủ công:
```powershell
dotnet test tests/Olaz.Tests/Olaz.Tests.csproj
dotnet build OlazWin.sln -p:Platform=x64
```

---

## Cấu trúc mã nguồn

```text
├── OlazWin.sln                 # Visual Studio / .NET 9 Solution
├── run.ps1                     # Script build & khởi chạy Velo.exe
├── nuget.config                # Nguồn NuGet mặc định
├── src/
│   ├── Olaz.Core/              # Core runtime: ASAR, Loopback server, SQLitePCL DAL,
│   │                           # Crypto (AES/GCM/CTR/zlib), DPAPI Cookies, NetworkProxy,
│   │                           # MediaLoader, DownloadManager, ChatFolders & Models
│   └── Olaz.App/               # Ứng dụng WinUI 3 (AssemblyName: Velo)
│       ├── Host/               # OfficialClientHost (WebView2), ZaloEngine, WindowsPlatformServices
│       ├── HostScripts/        # Preload shims & 20 adapter kết nối renderer Zalo
│       ├── Helpers/            # AvatarPalette, ThemeBrush, ImageCacheHelper
│       ├── Resources/Velo/     # VeloIcon.png & Velo.ico
│       └── Views/              # MainShellView, ChatView, LoginView, ContactsView, CloudView, ...
└── tests/
    └── Olaz.Tests/             # Bộ xUnit test (Crypto parity, SQLite, ASAR, Cookies, ChatFolders)
```

---

## Giấy phép

Phát hành theo giấy phép **GNU General Public License v3.0** ([LICENSE](LICENSE)), kế thừa và phát triển trên nền tảng kiến trúc từ [qnguyen3/zalo-swift-re](https://github.com/qnguyen3/zalo-swift-re).
