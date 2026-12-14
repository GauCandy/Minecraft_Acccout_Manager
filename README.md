# 🍪 Minecraft Account Manager

Cho bạn bè mượn tài khoản Minecraft **mà không phải đưa mật khẩu Microsoft**.

Bạn giữ tài khoản, chỉ gửi đi **mã NFA** (Minecraft Access Token): đủ để vào game, không đổi được mật khẩu, không vào được email, và tự hết hạn.

## Tính năng

- **Thêm tài khoản:** **Đăng nhập Microsoft** bằng mã thiết bị, **nhập cookie** (dán hoặc chọn file `.txt` / `.json`), hoặc **nhập refresh token** (dán chuỗi `M....`/`EwA...` lấy từ nơi khác).
- **📋 Quản lý nhiều tài khoản:** tích chọn để làm mới token, sao chép NFA hàng loạt.
- **🏷 Tag & bộ lọc** để phân loại tài khoản.
- **🌐 Proxy đa luồng:** giúp làm mới mã NFA nhanh hơn. N proxy thì làm mới N tài khoản cùng lúc thay vì lần lượt từng cái.
- **🎮 Đưa tài khoản vào game đang mở:** chọn tài khoản, bấm **Đưa vào game**, app đổi tài khoản đang đăng nhập trong Minecraft đang chạy — lần vào server tiếp theo dùng tài khoản đó. **Không cần mod, không cần mở lại game.** Cần cài sẵn một bộ **JDK (Java 17 trở lên)** trên máy; dùng được với mọi phiên bản, cả bản thuần lẫn Fabric/Forge.

## Cách dùng

**Proxy trong game:** bấm **Gắn vào game** trên thẻ SOCKS5, chọn client rồi bấm **Gắn proxy** khi game đang ở menu chính hoặc danh sách máy chủ. Có thể vào **Proxy trong game → Kết nối trực tiếp** để gỡ proxy. Tính năng này hỗ trợ Minecraft Java 1.21.11, 26.1, 26.1.1, 26.1.2, 26.2 và 26.3 bản gốc hoặc Fabric, kể cả qua Prism Launcher. Cần JDK có `java` và `jps`. Chỉ kết nối TCP mới dùng SOCKS5, còn phiên đăng nhập và phân giải tên máy chủ vẫn do game xử lý.

1. Windows: chạy bộ cài `.msi`. Linux Mint 21/22 x64: mở bộ cài `_amd64.deb`. Arch Linux x86_64: dùng `sudo pacman -U ./minecraft-account-manager-1.1.1-1-x86_64.pkg.tar.zst`. Sau khi cài, mở **Minecraft Account Manager** từ menu ứng dụng.
2. Bấm **🔑 Đăng nhập Microsoft** và nhập mã trên trang Microsoft.
3. Bấm **📋 Sao chép Token** rồi gửi cho người mượn. Hết hạn thì bấm **⚡ Làm mới Token**.

> ⚠️ Chỉ gửi mã NFA. Không chia sẻ thư mục `~/minecraft_cookie_manager/`, vì trong đó có cookie và refresh token.

## Điều khoản sử dụng và miễn trừ trách nhiệm

Trước khi đăng nhập, nhập cookie hoặc chia sẻ token, vui lòng đọc [Điều khoản sử dụng và miễn trừ trách nhiệm](DIEU-KHOAN-SU-DUNG.md). Chỉ sử dụng tài khoản được chủ sở hữu cho phép và phù hợp với quy định của dịch vụ liên quan. Cookie và token là thông tin xác thực nhạy cảm; việc chia sẻ có thể dẫn đến mất quyền truy cập hoặc lộ dữ liệu. Phần mềm được cung cấp theo hiện trạng, với giới hạn trách nhiệm trong phạm vi pháp luật cho phép.

## Build

Đóng gói agent cần JDK 17+ và Python 3. Script `packaging/build-agent.ps1` hoặc `packaging/build-agent.sh` tạo cả hai agent. Lần build đầu tải các thư viện đã khóa phiên bản và SHA256 cho agent SOCKS5.

Windows và Linux Mint dùng chung giao diện FluentAvaloniaUI và cùng dự án trong `desktop/`. Mã WPF trong `src/` thuộc bản Windows cũ.

Tạo cả bộ cài Windows x64 và Linux Mint/Ubuntu x64 trên Windows (cần .NET 10 SDK và Ubuntu WSL có `dpkg-deb`):

```powershell
.\packaging\build.ps1
```

Kết quả trong `publish/`:

- `MinecraftAccountManager-1.1.1-win-x64.msi`: cài theo tài khoản Windows, có shortcut và mục gỡ cài đặt.
- `MinecraftAccountManager_1.1.1_amd64.deb`: bộ cài Linux Mint 21/22 x64, kèm .NET runtime và mục menu ứng dụng.

Đóng gói cùng bản Linux cho Arch Linux x86_64 bằng `dpkg-deb`, GNU `tar` và `zstd`:

```sh
sh packaging/build-arch.sh publish/MinecraftAccountManager_1.1.1_amd64.deb
```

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
