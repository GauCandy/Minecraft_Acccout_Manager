# Cập nhật Minecraft Account Manager

## Người dùng

Khi mở app, app kiểm tra bản phát hành mới trên GitHub GauCandy/Minecraft_Acccout_Manager. Nếu có phiên bản cao hơn, nút cập nhật màu cam hiện ở bên phải thanh tiêu đề. Bấm nút để xem nội dung thay đổi, sau đó chọn **Cập nhật và mở lại**.

App tải file .exe, kiểm tra dung lượng, SHA256 và phiên bản trong file, rồi thay bản đang chạy và mở lại. Cookie và proxy trong kho của người dùng không bị thay đổi. Bản .exe trước đó được giữ cạnh app với đuôi **.previous**; nếu quá trình thay file hoặc mở lại thất bại, app cố gắng mở lại bản cũ.

Nếu bản phát hành thiếu file hoặc thông tin kiểm tra phù hợp, app hiển thị nút mở trang tải thủ công. Mất mạng không ngăn dùng các tính năng khác.

Để xem trước: bấm liên tiếp **5 lần vào số phiên bản trên thanh tiêu đề** (mỗi lần cách nhau dưới 2 giây), sau đó bấm nút cập nhật màu cam và **Chạy thử cập nhật**. Chế độ này không tải, cài hoặc khởi động lại app. Bấm số phiên bản 5 lần nữa để tắt xem thử và về trạng thái thật. Chức năng này được giấu dưới dạng easter egg, không có nút trong bảng tác giả.

## Phát hành bản mới

Từ bản 1.0.5 có bộ cài Windows `.msi` và Linux Mint `.deb`. Chạy `packaging/build.ps1` để tạo hai gói. Khi phát hành vẫn đính kèm EXE độc lập với nhãn `auto-update-win-x64`: các bản Windows hiện có tiếp tục dùng EXE này để cập nhật, kể cả khi ứng dụng được cài bằng MSI. Không gắn nhãn này cho bộ cài. Gắn EXE tương thích tên `MinecraftAccountManager.exe` nếu còn hỗ trợ updater v1.0.2.

Linux chọn gói theo hệ điều hành rồi kiểm tra dung lượng và SHA256 từ GitHub. Debian, Ubuntu và Mint x64 mở gói `_amd64.deb` bằng trình cài đặt hệ thống. Arch x86_64 tải gói `-x86_64.pkg.tar.zst` và hiện lệnh `sudo pacman -U` để người dùng cài. Sau khi cài, đóng và mở lại app. Hãy đính kèm cả hai gói Linux khi phát hành.

1. Sửa **Version** trong `desktop/MinecraftAccountManager.Desktop.csproj`, ví dụ `1.0.2`. Phiên bản giao diện và kiểm tra cập nhật tự lấy từ thông tin này.
2. Đóng gói:

       dotnet publish desktop/MinecraftAccountManager.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64

3. Tạo GitHub Release tại https://github.com/GauCandy/Minecraft_Acccout_Manager/releases với tag khớp phiên bản, ví dụ **v1.0.2**. Thêm ghi chú thay đổi để hiện trong app.
4. Tải file EXE độc lập lên mục Assets. Từ v1.0.3, updater nhận file có tên tùy ý nếu release chỉ có một EXE. Nếu có nhiều EXE, đặt nhãn `auto-update-win-x64` cho đúng một file Windows x64. Với GitHub CLI, đính kèm theo dạng `"TenBatKy.exe#auto-update-win-x64"`. Khi phát hành v1.0.3, giữ tên `MinecraftAccountManager.exe` để v1.0.2 nhận được bản chuyển tiếp. Nếu còn hỗ trợ nâng trực tiếp từ v1.0.1, đính kèm cùng bản EXE dưới tên MinecraftCookieManager.exe và chỉ đặt nhãn cập nhật trên file chính.
5. Không tải nhầm file .exe trong src/bin: đó có thể là bản cần các file phụ. Dùng đúng file .exe chạy độc lập trong publish.

GitHub cung cấp mã SHA256 cho asset sau khi tải lên. App dùng mã này và kiểm tra phiên bản bên trong file trước khi cài. Tag cao hơn nhưng file vẫn mang phiên bản cũ sẽ bị từ chối để tránh cập nhật sai.

EXE cho updater Windows nằm ở `publish/win-x64/MinecraftAccountManager.exe` và dùng cùng giao diện với bộ cài Linux.

## Kiểm tra bản sửa

Đã kiểm tra parser release, không hạ phiên bản, bỏ qua draft/pre-release, xác minh SHA256 và phiên bản file, file tải thiếu, hủy tải, thay file và giữ bản trước, rollback khi khởi động lỗi, từ chối parent không khớp, và giao diện xem thử. Các bài kiểm tra dùng file mẫu trong thư mục riêng và mô phỏng mạng/khởi động lại; không dùng cookie hay thay bản cài của người dùng. Bản phát hành thực tế mới hơn chưa có tại thời điểm kiểm tra, nên chưa thử cài từ một release GitHub thật mới hơn.

