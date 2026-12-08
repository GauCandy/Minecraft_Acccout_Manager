# 🍪 Minecraft Account Manager

Cho bạn bè mượn tài khoản Minecraft **mà không phải đưa mật khẩu Microsoft**.

Bạn giữ tài khoản, chỉ gửi đi **mã NFA** (Minecraft Access Token): đủ để vào game, không đổi được mật khẩu, không vào được email, và tự hết hạn.

## Tính năng

- **Thêm tài khoản:** **Đăng nhập Microsoft** bằng mã thiết bị hoặc **nhập cookie** (dán hoặc chọn file `.txt` / `.json`). Mục nhập refresh token đang tạm gỡ để sửa lỗi.
- **📋 Quản lý nhiều tài khoản:** tích chọn để làm mới token, sao chép NFA hàng loạt.
- **🏷 Tag & bộ lọc** để phân loại tài khoản.
- **🌐 Proxy đa luồng:** giúp làm mới mã NFA nhanh hơn. N proxy thì làm mới N tài khoản cùng lúc thay vì lần lượt từng cái.

## Cách dùng

1. Windows: chạy bộ cài `.msi`. Linux Mint 21/22 x64: mở bộ cài `_amd64.deb` bằng trình cài đặt phần mềm. Sau khi cài, mở **Minecraft Account Manager** từ menu ứng dụng.
2. Bấm **🔑 Đăng nhập Microsoft** và nhập mã trên trang Microsoft.
3. Bấm **📋 Sao chép Token** rồi gửi cho người mượn. Hết hạn thì bấm **⚡ Làm mới Token**.

> ⚠️ Chỉ gửi mã NFA. Không chia sẻ thư mục `~/minecraft_cookie_manager/`, vì trong đó có cookie và refresh token.

## Điều khoản sử dụng và miễn trừ trách nhiệm

Trước khi đăng nhập, nhập cookie hoặc chia sẻ token, vui lòng đọc [Điều khoản sử dụng và miễn trừ trách nhiệm](DIEU-KHOAN-SU-DUNG.md). Chỉ sử dụng tài khoản được chủ sở hữu cho phép và phù hợp với quy định của dịch vụ liên quan. Cookie và token là thông tin xác thực nhạy cảm; việc chia sẻ có thể dẫn đến mất quyền truy cập hoặc lộ dữ liệu. Phần mềm được cung cấp theo hiện trạng, với giới hạn trách nhiệm trong phạm vi pháp luật cho phép.

## Build

Windows và Linux Mint dùng chung giao diện FluentAvaloniaUI và cùng dự án trong `desktop/`. Mã WPF trong `src/` thuộc bản Windows cũ.

Tạo cả bộ cài Windows x64 và Linux Mint/Ubuntu x64 trên Windows (cần .NET 10 SDK và Ubuntu WSL có `dpkg-deb`):

```powershell
.\packaging\build.ps1
```

Kết quả trong `publish/`:

- `MinecraftAccountManager-1.0.5-win-x64.msi`: cài theo tài khoản Windows, có shortcut và mục gỡ cài đặt.
- `MinecraftAccountManager_1.0.5_amd64.deb`: bộ cài Linux Mint 21/22 x64, kèm .NET runtime và mục menu ứng dụng.

Cả hai bản giữ dữ liệu trong `~/minecraft_cookie_manager/`; gỡ ứng dụng không xóa dữ liệu này. Không cần cài .NET riêng trên máy sử dụng. Linux cần các thư viện hệ thống được khai báo trong gói `.deb`; trình cài đặt giải quyết các phụ thuộc này.

Chỉ đóng gói EXE Windows để phục vụ auto update của các bản đang có:

```powershell
dotnet publish desktop/MinecraftAccountManager.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

Kiểm tra bộ xử lý đa luồng và chọn gói cập nhật Linux (không gọi Microsoft, không dùng tài khoản thật):

```powershell
dotnet run --project desktop/MinecraftAccountManager.Desktop.csproj -- --self-test
```

Cảm ơn **JerTran (Discord)** đã tài trợ dự án ♡ · Giấy phép [AGPL-3.0](LICENSE)
