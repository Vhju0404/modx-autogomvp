# Hướng Dẫn Sử Dụng — MOD X Auto Gom Vật Phẩm Theo ID (`v1.0.0`)

## 1. Khởi chạy
1. Giải nén file ZIP ra thư mục riêng (vd `C:\ModX_AutoGomVP\`), không chạy trực tiếp trong WinRAR.
2. Mở `ModX_HTeam_AutoGomVP.exe` — bảng Web QLTK tự động bật tại `http://127.0.0.1:20329` (khay hệ thống có icon MOD X để mở lại nhanh).

## 2. Nhập ID Vật Phẩm cần gom
- Ngay thanh **🎯 ID Vật Phẩm Cần Gom** đầu trang, gõ danh sách ID cách nhau dấu phẩy hoặc dải số (vd `457, 14-20, 380`), hoặc bấm các nút Preset nhanh bên dưới.
- Tick sẵn 3 tùy chọn an toàn:
  - **Quét & rút Rương:** Acc Chuyển tự soi cả rương đồ và về nhà rút ra giao.
  - **Acc Nhận tự cất Rương:** Acc Nhận đầy hành trang tự về nhà cất vào rương rồi quay lại nhận tiếp.
  - **🔒 Khóa cứng CharID Nhận:** cấm tuyệt đối giao dịch theo tên, chỉ giao dịch đúng số `CharID` đã khóa.
- Bấm **💾 Lưu Nhanh**.

## 3. Thêm Acc Nhận & Acc Chuyển
1. Bấm **+ Thêm Acc Nhận** → dán `taikhoan|matkhau|sv7` (nên điền sẵn `CharID` nếu muốn ghim cứng ngay từ đầu; để `0` tool sẽ tự khóa cứng theo `CharID` thật ở lần đăng nhập đầu tiên). Có thể thêm nhiều Acc Nhận cùng server để tự xoay kho khi đầy.
2. Bấm **+ Thêm Acc Chuyển** → dán danh sách acc cần xả đồ (`taikhoan|matkhau|sv7`).
3. (Tuỳ chọn) Vào tab **Proxy & Nhật Ký Live** để dán và kiểm tra Proxy nếu chạy dàn nhiều acc.

## 4. Bật Gom Cuốn Chiếu
1. Bấm **▶ Bật Gom Cuốn Chiếu** ở góc trái dưới.
2. Chọn chế độ:
   - **[1] 👁 Chạy Hiện Tab (.NET 10):** mở cửa sổ game để xem trực tiếp (khuyến nghị Win 10/11 / Server 2016+).
   - **[2] 👻 Chạy Ẩn Tab (Rust IOCP):** chạy ngầm siêu nhẹ 0 cửa sổ (~52 KB/acc), tương thích cả **VPS Windows Server 2012 R2**.
3. Sau khi gom xong, mở tab **📊 Lịch Sử & Đối Soát** → bấm **📥 Xuất CSV Excel** để kiểm kê đầy đủ từng món theo `CharID`.

## Lưu ý xử lý trường hợp đặc biệt
- Nếu cột trạng thái báo **⚠ LỆCH CHARID**: nhân vật đang online trên Acc Nhận không khớp với `CharID` đã ghim cứng → bấm trực tiếp vào thẻ `⚠ LỆCH #...` để kiểm tra lại trước khi mở khóa.
- Nếu Acc Chuyển báo **TÚI ĐẦY 0 Ô**: trong rương vẫn còn đồ khớp ID nhưng hành trang đang kín đồ khác không còn chỗ rút → tool dừng an toàn (không tự vứt đồ), bạn chỉ cần dọn bớt 1–2 ô túi rồi bấm **Reset Cờ** chạy lại.
- Chạy vòng gom mới cho các acc cũ: bấm **↻ Reset Cờ Chạy Lại** rồi bấm **▶ Bật Gom Cuốn Chiếu**.
