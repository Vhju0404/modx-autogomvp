# MOD X · H TEAM — Auto Gom Vật Phẩm Theo ID (`v1.0.2`)

![MOD X · H TEAM — Auto Gom Vật Phẩm Theo ID v1.0.2](build/promo_banner.png)

Hệ thống tự động gom vật phẩm theo **ID vật phẩm (`itemTemplateId`)** cho Ngọc Rồng Online, dựng sạch 100% Clean-Room trên kiến trúc 3 tầng (**Go `1.20.14` Web QLTK** + **Rust IOCP `nro-swarm.exe`** + **.NET 10 Win32 `NroClient250.exe`**).

## Tính năng cốt lõi
- **Gom theo danh sách ID tùy chọn:** hỗ trợ nhập nhiều ID và dải ID (`457, 14-20, 380, 933-934`), có sẵn 8 nút Preset 1-click (Thỏi Vàng, Ngọc Rồng 1–7★, CSKB, Máy Dò, Đá Nâng Cấp, Sao Pha Lê, Bông Tai, TĐLT).
- **Khóa cứng `CharID` Acc Nhận (chống GD nhầm 3 lớp):**
  1. Cấm tuyệt đối fallback tìm/chấp nhận GD theo tên nhân vật (`PartnerCharID > 0` bắt buộc ở cả Go TradeHub, Rust IOCP lẫn `.NET 10`).
  2. Tự động khóa cứng `CharID` thật của Acc Nhận ở lần đăng nhập đầu tiên, hoặc cho người dùng ghim cứng tay `CharID` trước khi chạy — lệch 1 số là chặn GD và báo cảnh báo đỏ ngay lập tức.
  3. Acc Nhận kiểm tra 100% danh sách đồ đối tác bỏ vào khung GD phải nằm trong danh sách ID cần gom mới bấm xác nhận.
- **Tự soi xuyên Rương & rút Rương nhà (`cmd -35` / `cmd -40`):**
  - Ngay khi Acc Chuyển đăng nhập, tool đọc luôn cả **Hành trang** lẫn **Rương đồ**: không có món nào khớp ID → chốt `XONG (0 đồ)` đóng ngay sau vài giây.
  - Có đồ trong Rương → tự về nhà rút (`getItem(0, slot)`) rồi XMap ra điểm hẹn (`Đảo Kame` / `Siêu Thị`) xả cho Acc Nhận; nhiều hơn 8 ô hoặc còn trong rương tự xoay nhiều lượt tới khi sạch hẳn.
  - Túi đầy cứng đồ khác (0 ô trống) → dừng an toàn & báo cảnh báo, tuyệt đối không tự vứt đồ.
  - Acc Nhận đầy hành trang → tự về nhà cất Rương (`getItem(1, slot)`), đầy cả Rương tự xoay sang Acc Nhận kế tiếp.
- **Chọn 2 chế độ ngay khi bấm Chạy:** `[1] Hiện tab (.NET 10 Win32)` hoặc `[2] Ẩn tab (Rust IOCP ~52 KB/acc, 0% GPU)`.
- **Tương thích Windows rộng (Win 7 / Win Server 2012 R2 → Win 11):** Go QLTK build bằng `go1.20.14` (`OS=6.1 SUB=6.1`) và Rust `nro-swarm.exe` build sạch `ProcessPrng` cho VPS 2012 R2+.
- **Bảo mật & Đối soát:** mật khẩu mã hóa cục bộ AES-256-GCM (`data\.vault.key`), truyền kín qua `--stdin-launch`, Proxy HTTP/SOCKS5 fail-closed, xuất lịch sử gom ra CSV mở thẳng bằng Excel.

## Nhật ký sửa lỗi `v1.0.2`
- **Chống lag map mất người khi vừa Capsule tới điểm hẹn (`GomTradeEngine.cs` + `trade_nav.rs`):** bắt buộc hạ cánh vững (chờ hết tàu `isTeleport` + xả `charMove`) và trễ ổn định tối thiểu `2.4s` sau khi vừa Capsule vào Đảo Kame / Siêu Thị (`+1.2s` sau khi chạm đất) trước khi gửi `requestChangeZone` (`cmd 21`) / `openUIZone()`; giãn nhịp thử lại đổi khu lên `4.5s` và đưa chọn khu từ `OnZoneListReceived` về tick đã ổn định.
- **Tự cứu khu lag (ghost zone):** nếu đã vào đúng khu đối tác khóa mà quá `20s` vẫn không hiện nhân vật đối tác trong khu thì tự báo `MeetZoneFailed` để TradeHub chuyển cả 2 acc sang khu sạch mới.

## Nhật ký sửa lỗi `v1.0.1`
- **Sửa lỗi không rút đồ trong Rương nhà (`cmd -35` / `ME_LOAD_ALL`):** vá đồng bộ C# (`Controller.cs` + `GomInventory.cs`) dùng đúng chỉ số mảng thật thay vì `indexUI` mặc định `0`; Rust (`rx_world.rs`) đánh dấu `bag_synced`/`box_synced` ngay ở gói `ME_LOAD_ALL`; tự áp sát NPC 3 (`Rương đồ`) mở rương + bỏ qua ô kẹt sau 2 lần thử; Go TradeHub tự tính lại `SenderPreAction` khi nhận đồng bộ rương muộn trước khi gán phiên.
- **Sửa lỗi đổi khu Đảo Kame / Siêu Thị bị treo trên trời (`cy = 5`):** bổ sung `EnsureGrounded` / `ensure_grounded` hạ cánh mượt theo bậc `<= 96px` sau `450ms` ổn định map; chặn C# gọi `TeleportTo` / `SuspendPhysicsFor` đè khi đang rơi tàu (`isTeleport` / `isUsePlane`) và sửa off-by-one `MapGrid::find_floor_y` ở Rust.
- **Sửa lỗi mãi không GD xong dẫn tới timeout 100s:** gỡ deadlock `ApproachPartner` giữa `snapFloor` và `partner.y` (đồng bộ `ComputeApproachTarget`, Acc Nhận đứng yên cố định mặt đất, Acc Chuyển áp sát tới đúng tọa độ rồi gửi `charMove` + `giaodich(0)`); sửa lỗi báo hỏng khu sớm trước cooldown 10s của TeaMobi; đồng bộ chế độ Hiện/Ẩn khi đánh thức Acc Nhận và giữ gói `initial_sync` ở C# tới khi IPC kết nối.

## Cách build sạch 1 click
Chạy `build.bat` tại thư mục gốc để build đủ cả 3 tầng, chạy toàn bộ unit test (`go test -race`, `cargo test`, `NroClient250.exe --selftest`) và kiểm tra PE header tương thích Windows.
Chạy `pack_release.bat` để đóng gói `release\ModX_HTeam_AutoGomVP_v100_Public.zip`.
