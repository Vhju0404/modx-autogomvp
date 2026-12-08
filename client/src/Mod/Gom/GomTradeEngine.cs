using System;
using System.Collections.Generic;
using System.Text.Json;
using Mod.Core;

namespace Mod.Gom
{
    public enum GomTradeSubState
    {
        Idle,
        PrepHome,
        NavMeetMap,
        FindOrJoinZone,
        ApproachPartner,
        PutItems,
        WaitLockAndVerify,
        WaitComplete,
        VerifyingResult
    }

    /// <summary>
    /// Máy trạng thái giao dịch gom vật phẩm đa ID 1-1:
    /// - Khóa cứng PartnerCharId > 0 (cấm tuyệt đối fallback tìm/nhận theo tên nhân vật).
    /// - Tự rút đồ khớp ID từ Rương nhà (Acc Chuyển) & tự cất Rương khi đầy túi (Acc Nhận).
    /// - Lọc bỏ option 30 + bắt RX action=2 từ chối ô không thể GD + giới hạn tối đa 8 ô/lượt.
    /// </summary>
    public sealed class GomTradeEngine
    {
        private readonly GomBridge _bridge;
        private GomTradeAssignment _active;
        private GomTradeSubState _sub = GomTradeSubState.Idle;
        private string _status = "";
        private long _subEnteredAt, _panelOpenedAt, _tradeClosedAt, _lastInviteAt, _lastTeleAt, _lastPutAt, _lockSentAt, _arrivedMeetAt, _arrivedHomeAt, _lastChestProgressAt, _chestAt, _zoneAskAt, _zoneSwAt, _partnerSeenAt, _teleportStuckSinceAt;
        private (int bagQ, int boxQ, int bagF, int boxF) _lastChestSig;
        private bool _sentArrived, _sentInvited, _sentLock, _sentConfirm, _friendLocked, _zoneLockedSent, _waitingZoneList, _chestMenuSent;
        private int _putCursor, _putQtyTotal, _zoneTries, _chestLastSlot = -1, _chestSlotTries, _pendingPickZone = -1;
        private SortedDictionary<int, int> _bagBeforeMap = new SortedDictionary<int, int>();
        private readonly List<(int arrIdx, sbyte uiIdx)> _putSlots = new List<(int, sbyte)>(8);
        private readonly List<sbyte> _putSentUi = new List<sbyte>(8);
        private readonly HashSet<int> _rejectedSlots = new HashSet<int>();
        private readonly HashSet<int> _chestSkipSlots = new HashSet<int>();

        public GomTradeEngine(GomBridge bridge) { _bridge = bridge; }
        public bool IsActive => _active != null && _sub != GomTradeSubState.Idle;
        public GomTradeSubState SubState => _sub;
        public string StatusText => _status;

        /// <summary>
        /// KHÓA CỨNG CHARID: chỉ trả true khi PartnerCharId > 0 và inviterCharId == PartnerCharId.
        /// Cấm tuyệt đối fallback so theo tên nhân vật để triệt tiêu 100% rủi ro GD nhầm.
        /// </summary>
        public bool ShouldAcceptIncomingTrade(int inviterCharId)
        {
            var a = _active;
            if (a == null || inviterCharId <= 0 || a.PartnerCharId <= 0) return false;
            return inviterCharId == a.PartnerCharId;
        }

        public static bool VerifyOfferMultiPure(IList<int> targetIds, (int tplId, int qty)[] friendItems, out int totalQty, out string err)
        {
            totalQty = 0;
            err = "";
            if (friendItems == null || friendItems.Length == 0)
            {
                err = "Đối tác khóa rỗng";
                return false;
            }
            for (int i = 0; i < friendItems.Length; i++)
            {
                if (!GomInventory.IsTarget(friendItems[i].tplId, targetIds))
                {
                    err = "Vật phẩm ID " + friendItems[i].tplId + " không nằm trong danh sách gom";
                    return false;
                }
                totalQty += System.Math.Max(1, friendItems[i].qty);
            }
            if (totalQty <= 0) { err = "Số lượng = 0"; return false; }
            return true;
        }

        public void Assign(GomTradeAssignment a, GomRuntimeConfig cfg = null)
        {
            if (a == null || a.PartnerCharId <= 0)
            {
                _status = "Từ chối phiên GD: thiếu PartnerCharId khóa cứng";
                return;
            }
            if (_active != null && _active.SessionId == a.SessionId && _sub != GomTradeSubState.Idle)
            {
                _active.MeetMapId = a.MeetMapId;
                _active.MeetZoneId = a.MeetZoneId;
                _active.IsZonePicker = a.IsZonePicker;
                return;
            }
            // Phòng thủ: nếu phiên cũ đang ở VerifyingResult khi có lệnh mới, đẩy bù InventorySynced trước khi Clear
            if (_sub == GomTradeSubState.VerifyingResult && cfg != null)
            {
                _bridge.SendInventorySynced(false, false, "trade_preempt_sync", cfg);
            }
            Clear(true);
            _active = a;
            bool needPrep = a.PreAction == "withdraw_items" || a.PreAction == "store_items";
            string prepLabel = a.PreAction == "withdraw_items" ? "Về nhà rút đồ từ rương" : "Về nhà cất đồ vào rương";
            SetSub(needPrep ? GomTradeSubState.PrepHome : GomTradeSubState.NavMeetMap, needPrep ? prepLabel : ("Ra điểm hẹn M" + a.MeetMapId));
        }

        public void OnZoneUpdate(JsonElement data)
        {
            if (_active == null || data.ValueKind != JsonValueKind.Object) return;
            string sid = GomRuntimeConfig.Str(data, "session_id", "");
            if (!string.IsNullOrEmpty(sid) && sid != _active.SessionId) return;
            int nm = GomRuntimeConfig.Int(data, "meet_map_id", _active.MeetMapId);
            if (nm == GomRuntimeConfig.MapDaoKame || nm == GomRuntimeConfig.MapSieuThi) _active.MeetMapId = nm;
            _active.MeetZoneId = GomRuntimeConfig.Int(data, "meet_zone_id", -1);
            _zoneTries = 0;
            _waitingZoneList = false;
            if (_sub == GomTradeSubState.ApproachPartner && _active.MeetZoneId >= 0 && TileMap.zoneID != _active.MeetZoneId)
                SetSub(GomTradeSubState.FindOrJoinZone, "Sang khu hẹn K" + _active.MeetZoneId);
        }

        public void OnCancelCommand(string sid, string reason)
        {
            if (_active == null) return;
            if (!string.IsNullOrEmpty(sid) && sid != _active.SessionId) return;
            Abort(string.IsNullOrEmpty(reason) ? "Hủy theo lệnh QLTK" : reason, false);
        }

        public void OnTradeEvent(sbyte action, int playerId, int friendMoney)
        {
            if (action == 0)
            {
                if (ShouldAcceptIncomingTrade(playerId))
                {
                    try { GameCanvas.endDlg(); } catch { }
                    try { Service.gI().giaodich(1, playerId, -1, -1); } catch { }
                }
                return;
            }
            if (action == 1)
            {
                if (_active == null || !ShouldAcceptIncomingTrade(playerId))
                {
                    ForceClosePanel(true);
                    return;
                }
                _panelOpenedAt = Environment.TickCount64;
                _sentLock = _sentConfirm = _friendLocked = false;
                _putCursor = _putQtyTotal = 0;
                _putSlots.Clear();
                _putSentUi.Clear();
                _rejectedSlots.Clear();
                _bagBeforeMap = GomInventory.SnapshotBagCounts(GameOps.Me?.arrItemBag, _active.TargetItemIds);
                _bridge.SendTradeProgress(_active.SessionId, "accepted", 0, null, 0, 0, 0, 0, 0, 0, 0, "");
                if (_active.IsGiver)
                {
                    int cap = System.Math.Clamp(_active.MaxSlots, 1, GomRuntimeConfig.MaxTradeSlots);
                    GomInventory.FindMatchedBagSlots(GameOps.Me?.arrItemBag, _active.TargetItemIds, _rejectedSlots, cap, _putSlots);
                    if (_putSlots.Count == 0) { Abort("Không còn vật phẩm hợp lệ trong hành trang", true); return; }
                    SetSub(GomTradeSubState.PutItems, "Bỏ " + _putSlots.Count + " ô vật phẩm vào GD");
                }
                else SetSub(GomTradeSubState.WaitLockAndVerify, "Chờ #" + _active.PartnerCharId + " khóa GD");
            }
            else if (action == 2)
            {
                // Server từ chối ô indexUI (không thể giao dịch)
                _rejectedSlots.Add(playerId);
            }
            else if (action == 6)
            {
                if (_active != null) _friendLocked = true;
            }
            else if (action == 7)
            {
                if (_active != null && _panelOpenedAt > 0 && _sub != GomTradeSubState.VerifyingResult)
                {
                    _tradeClosedAt = Environment.TickCount64;
                    SetSub(GomTradeSubState.VerifyingResult, "Đối soát tồn kho sau GD");
                }
            }
        }

        /// <summary>
        /// Tính tọa độ áp sát đối tác đồng nhất giữa bước di chuyển và kiểm tra tới nơi (chống kẹt vô tận khi đối tác treo trên trời).
        /// </summary>
        public static (int dstX, int dstY, bool waitLanding) ComputeApproachTarget(
            int partnerX, int partnerY, int partnerFloorY, bool partnerTeleporting, long elapsedSeenMs)
        {
            bool inSky = partnerTeleporting || partnerY <= 24;
            bool hovering = System.Math.Abs(partnerFloorY - partnerY) > 40;
            bool waitLanding = (inSky || hovering) && elapsedSeenMs < 4000L;
            if (!hovering || waitLanding)
                return (partnerX, partnerFloorY, inSky && waitLanding);
            return (partnerX, partnerY, false);
        }

        public void OnZoneListReceived()
        {
            if (!_waitingZoneList || _active == null) return;
            _waitingZoneList = false;
            try
            {
                if (GameCanvas.panel != null && GameCanvas.panel.isShow && GameCanvas.panel.type == Panel.TYPE_ZONE)
                    GameCanvas.panel.hide();
            }
            catch { }
            var scr = GameScr.gI();
            if (scr?.zones == null || scr.numPlayer == null) return;
            int len = System.Math.Min(scr.zones.Length, scr.numPlayer.Length);
            int best = -1, minPl = int.MaxValue;
            int fallback = -1, fbMinPl = int.MaxValue;
            for (int i = 0; i < len; i++)
            {
                int zid = scr.zones[i];
                int np = scr.numPlayer[i];
                int mp = (scr.maxPlayer != null && i < scr.maxPlayer.Length) ? scr.maxPlayer[i] : 15;
                if (mp > 0 && np >= mp - 1) continue;
                if (zid >= 0 && np < fbMinPl) { fbMinPl = np; fallback = zid; }
                if (zid < 2) continue;
                if (np == 0) { best = zid; break; }
                if (np < minPl) { minPl = np; best = zid; }
            }
            if (best < 0) best = fallback;
            if (best >= 0 && best != TileMap.zoneID)
            {
                _pendingPickZone = best;
                _zoneSwAt = Environment.TickCount64;
                Service.gI().requestChangeZone(best, -1);
            }
            else if (best == TileMap.zoneID || TileMap.zoneID >= 2)
                LockCurrentMeetZone();
        }

        public void Abort(string reason, bool notifyGo)
        {
            string sid = _active?.SessionId ?? "";
            ForceClosePanel(true);
            if (notifyGo && !string.IsNullOrEmpty(sid))
                _bridge.SendTradeProgress(sid, "cancelled", 0, null, 0, 0, 0, 0, 0, 0, 0, reason);
            Clear(false);
            _status = reason ?? "Đã hủy GD";
        }

        public void Tick(long now, GomRuntimeConfig cfg)
        {
            if (_active == null || _sub == GomTradeSubState.Idle) return;
            if (_active.AssignedAtMs > 0 && now - _active.AssignedAtMs > (long)_active.TimeoutSec * 1000L)
            {
                Abort("Quá hạn phiên GD (" + _active.TimeoutSec + "s)", true);
                return;
            }
            if (_panelOpenedAt > 0 && _sub >= GomTradeSubState.PutItems && _sub <= GomTradeSubState.WaitComplete && now - _panelOpenedAt > 35000L)
            {
                Abort("Treo bảng GD quá 35s", true);
                return;
            }
            switch (_sub)
            {
                case GomTradeSubState.PrepHome: TickPrepHome(now, cfg); break;
                case GomTradeSubState.NavMeetMap: TickNavMeetMap(now); break;
                case GomTradeSubState.FindOrJoinZone: TickFindOrJoinZone(now); break;
                case GomTradeSubState.ApproachPartner: TickApproachPartner(now); break;
                case GomTradeSubState.PutItems: TickPutItems(now); break;
                case GomTradeSubState.WaitLockAndVerify: TickWaitLockAndVerify(now); break;
                case GomTradeSubState.WaitComplete:
                    if (now - _subEnteredAt > 12000L) Abort("Quá 12s chưa đóng GD", true);
                    break;
                case GomTradeSubState.VerifyingResult: TickVerifyResult(now, cfg); break;
            }
        }

        /// <summary>
        /// Đảm bảo nhân vật đã hạ cánh an toàn xuống mặt đất sau khi đổi khu / bay Capsule (chống treo trên trời cy <= 10).
        /// Không bao giờ gọi TeleportTo / SuspendPhysicsFor trong lúc tàu Teleport đang hạ cánh (me.isTeleport == true).
        /// </summary>
        public bool EnsureGroundedIdle(long now) => EnsureGrounded(now);

        private bool EnsureGrounded(long now)
        {
            Char me = GameOps.Me;
            if (me == null || Char.isLoadingMap || Char.ischangingMap || me.isUsePlane) return false;
            if (me.isTeleport)
            {
                bool hasMyPod = false;
                if (Teleport.vTeleport != null)
                {
                    for (int i = 0; i < Teleport.vTeleport.size(); i++)
                    {
                        if (Teleport.vTeleport.elementAt(i) is Teleport tp && tp.isMe) { hasMyPod = true; break; }
                    }
                }
                if (_teleportStuckSinceAt == 0) _teleportStuckSinceAt = now;
                if (!hasMyPod || now - _teleportStuckSinceAt > 6000L)
                {
                    me.isTeleport = false;
                    me.statusMe = 4;
                    _teleportStuckSinceAt = 0;
                }
                return false;
            }
            _teleportStuckSinceAt = 0;
            if (TileMap.isInAirMap() || TileMap.pxh <= 48) return true;

            int floorY = GameOps.FindFloorY(me.cx, System.Math.Max(24, me.cy));
            bool inSky = me.cy <= 24 || (floorY > me.cy && floorY - me.cy > 24);
            if (!inSky) return true;

            if (now - _lastTeleAt >= 200L)
            {
                _lastTeleAt = now;
                int safeX = System.Math.Clamp(me.cx, 24, System.Math.Max(24, TileMap.pxw - 24));
                GameOps.TeleportTo(safeX, floorY, snapFloor: false, maxHopPx: 96);
            }
            return false;
        }

        private void TickPrepHome(long now, GomRuntimeConfig cfg)
        {
            int home = 21 + (GameOps.Me != null ? System.Math.Clamp(GameOps.Me.cgender, 0, 2) : 0);
            if (TileMap.mapID != home)
            {
                _arrivedHomeAt = 0;
                _chestMenuSent = false;
                _chestSkipSlots.Clear();
                _chestLastSlot = -1;
                _chestSlotTries = 0;
                if (!MapRouter.Instance.IsBusy) MapRouter.Instance.GoTo(home);
                _status = "Về nhà thao tác rương";
                return;
            }
            if (!EnsureGrounded(now)) { _status = "Chờ ổn định tại nhà..."; return; }

            Char me = GameOps.Me;
            // Áp sát NPC 3 (Rương đồ) & mở rương 1 lần để TeaMobi đồng bộ mới nhất arrItemBox + mở phiên rương server-side
            if (!_chestMenuSent)
            {
                Npc chestNpc = GameOps.FindNpc(3);
                if (chestNpc != null && me != null)
                {
                    if (System.Math.Abs(me.cx - chestNpc.cx) > 55 || System.Math.Abs(me.cy - chestNpc.cy) > 55)
                    {
                        if (now - _lastTeleAt >= 200L)
                        {
                            _lastTeleAt = now;
                            GameOps.TeleportTo(chestNpc.cx, chestNpc.cy, snapFloor: true, maxHopPx: 96);
                        }
                        _status = "Đi tới Rương đồ tại nhà...";
                        return;
                    }
                    _chestMenuSent = true;
                    _chestAt = now;
                    try { Service.gI().charMove(); } catch { }
                    try { Service.gI().openMenu(3); } catch { }
                    _status = "Mở Rương đồ kiểm tra vật phẩm...";
                    return;
                }
                _chestMenuSent = true;
            }
            if (GameCanvas.menu != null && GameCanvas.menu.showMenu)
            {
                if (!GameOps.SelectMenuContains("ruong", "mo")) GameOps.SelectMenuIndex(0);
                _chestAt = now;
                return;
            }

            GomInventory.CountMatched(me?.arrItemBag, _active.TargetItemIds, out int curBagQ, out _);
            GomInventory.CountMatched(me?.arrItemBox, _active.TargetItemIds, out int curBoxQ, out _);
            var sig = (curBagQ, curBoxQ, GomInventory.CountFreeSlots(me?.arrItemBag), GomInventory.CountFreeSlots(me?.arrItemBox));
            if (_arrivedHomeAt == 0)
            {
                _arrivedHomeAt = now;
                _lastChestProgressAt = now;
                _lastChestSig = sig;
            }
            else if (sig != _lastChestSig)
            {
                _lastChestSig = sig;
                _lastChestProgressAt = now;
                _chestLastSlot = -1;
                _chestSlotTries = 0;
            }
            bool timedOut = now - _arrivedHomeAt > 35000L || now - _lastChestProgressAt > 9000L;
            if (!timedOut)
            {
                if (now - _chestAt < 650L) return;
                _chestAt = now;

                if (_active.PreAction == "withdraw_items")
                {
                    if (GomInventory.CountFreeSlots(me?.arrItemBag) > 0)
                    {
                        int slot = PickNextChestSlot(me?.arrItemBox, _active.TargetItemIds);
                        if (slot >= 0)
                        {
                            Service.gI().getItem(0, (sbyte)slot);
                            _status = "Rút đồ từ rương ô #" + slot + "...";
                            return;
                        }
                    }
                }
                else if (_active.PreAction == "store_items")
                {
                    if (GomInventory.CountFreeSlots(me?.arrItemBox) > 0)
                    {
                        int slot = PickNextChestSlot(me?.arrItemBag, _active.TargetItemIds);
                        if (slot >= 0)
                        {
                            Service.gI().getItem(1, (sbyte)slot);
                            _status = "Cất đồ vào rương ô #" + slot + "...";
                            return;
                        }
                    }
                }
            }
            try
            {
                if (GameCanvas.panel != null && GameCanvas.panel.isShow && GameCanvas.panel.type == 2)
                    GameCanvas.panel.hide();
            }
            catch { }
            _bridge.SendInventorySynced(false, false, timedOut ? "prep_timeout" : ("prep_" + _active.PreAction), cfg);
            if (_active.PreAction == "withdraw_items")
            {
                GomInventory.CountMatched(me?.arrItemBag, _active.TargetItemIds, out int afterBagQ, out _);
                if (afterBagQ <= 0)
                {
                    Abort("Không rút được vật phẩm từ rương vào hành trang", true);
                    return;
                }
            }
            SetSub(GomTradeSubState.NavMeetMap, "Ra điểm hẹn M" + _active.MeetMapId);
        }

        private int PickNextChestSlot(Item[] arr, IList<int> targetIds)
        {
            while (true)
            {
                int slot = GomInventory.FindFirstMatchedSlot(arr, targetIds, _chestSkipSlots);
                if (slot < 0) return -1;
                if (slot == _chestLastSlot)
                {
                    _chestSlotTries++;
                    if (_chestSlotTries >= 2)
                    {
                        _chestSkipSlots.Add(slot);
                        _chestLastSlot = -1;
                        _chestSlotTries = 0;
                        continue;
                    }
                }
                else
                {
                    _chestLastSlot = slot;
                    _chestSlotTries = 1;
                }
                return slot;
            }
        }

        private void TickNavMeetMap(long now)
        {
            if (TileMap.mapID == _active.MeetMapId)
            {
                _arrivedMeetAt = now;
                _zoneLockedSent = false;
                _zoneTries = 0;
                _pendingPickZone = -1;
                SetSub(GomTradeSubState.FindOrJoinZone, "Vào khu hẹn M" + _active.MeetMapId);
                return;
            }
            if (!MapRouter.Instance.IsBusy) MapRouter.Instance.GoTo(_active.MeetMapId);
            _status = "Bay tới điểm hẹn M" + _active.MeetMapId;
        }

        private void TickFindOrJoinZone(long now)
        {
            if (TileMap.mapID != _active.MeetMapId) { SetSub(GomTradeSubState.NavMeetMap, "Quay lại điểm hẹn"); return; }
            if (Char.isLoadingMap) return;
            if (_active.MeetZoneId >= 0)
            {
                if (TileMap.zoneID == _active.MeetZoneId)
                {
                    _partnerSeenAt = 0;
                    SetSub(GomTradeSubState.ApproachPartner, "Đợi #" + _active.PartnerCharId + " K" + TileMap.zoneID);
                    return;
                }
                if (_zoneTries >= 5 && now - _zoneSwAt >= 3500L)
                {
                    _bridge.SendMeetZoneFailed(_active.SessionId, _active.MeetMapId, _active.MeetZoneId, "Không vào được K" + _active.MeetZoneId);
                    _active.MeetZoneId = -1;
                    _zoneTries = 0;
                    _pendingPickZone = -1;
                    return;
                }
                if (now - _zoneSwAt >= 3500L) { _zoneSwAt = now; _zoneTries++; Service.gI().requestChangeZone(_active.MeetZoneId, -1); }
                _status = "Vào khu hẹn K" + _active.MeetZoneId + " (thử " + _zoneTries + "/5)";
                return;
            }
            if (!_active.IsZonePicker && now - _arrivedMeetAt < 4500L) { EnsureGrounded(now); _status = "Chờ Acc Nhận chốt khu..."; return; }
            int others = GameScr.vCharInMap != null ? GameScr.vCharInMap.size() : 0;
            if (TileMap.zoneID >= 2 && (others <= 6 || (_pendingPickZone == TileMap.zoneID && others < 12)))
            {
                LockCurrentMeetZone();
                return;
            }
            if (now - _zoneAskAt >= 4000L)
            {
                _zoneAskAt = now;
                _waitingZoneList = true;
                Service.gI().openUIZone();
            }
            _status = "Tìm khu vắng điểm hẹn...";
        }

        private void LockCurrentMeetZone()
        {
            _active.MeetZoneId = TileMap.zoneID;
            if (!_zoneLockedSent)
            {
                _zoneLockedSent = true;
                int pl = GameScr.vCharInMap != null ? GameScr.vCharInMap.size() + 1 : 1;
                _bridge.SendMeetZoneLocked(_active.SessionId, TileMap.mapID, TileMap.zoneID, pl, 15);
            }
            _partnerSeenAt = 0;
            SetSub(GomTradeSubState.ApproachPartner, "Chốt khu K" + TileMap.zoneID);
        }

        private void TickApproachPartner(long now)
        {
            if (TileMap.mapID != _active.MeetMapId) { SetSub(GomTradeSubState.NavMeetMap, "Quay lại điểm hẹn"); return; }
            if (_active.MeetZoneId >= 0 && TileMap.zoneID != _active.MeetZoneId) { SetSub(GomTradeSubState.FindOrJoinZone, "Vào K" + _active.MeetZoneId); return; }
            if (!EnsureGrounded(now)) { _status = "Hạ cánh K" + TileMap.zoneID + "..."; return; }

            Char me = GameOps.Me;
            // Acc Nhận: giữ vững mặt đất cách xa mép cổng (không chạy đuổi theo Acc Chuyển)
            if (!_active.IsGiver)
            {
                if (me != null && TileMap.pxw > 240 && (me.cx < 84 || me.cx > TileMap.pxw - 84))
                {
                    if (now - _lastTeleAt >= 200L)
                    {
                        _lastTeleAt = now;
                        int safeX = System.Math.Clamp(me.cx, 120, TileMap.pxw - 120);
                        int safeY = GameOps.FindFloorY(safeX, System.Math.Max(24, me.cy));
                        GameOps.TeleportTo(safeX, safeY, snapFloor: false, maxHopPx: 96);
                    }
                    _status = "Chỉnh vị trí đứng kho K" + TileMap.zoneID;
                    return;
                }
                Char pRecv = GameScr.findCharInMap(_active.PartnerCharId);
                if (pRecv != null && !_sentArrived) { _sentArrived = true; _bridge.SendTradeProgress(_active.SessionId, "arrived", 0, null, 0, 0, 0, 0, 0, 0, 0, ""); }
                _status = pRecv != null
                    ? ("Chờ #" + _active.PartnerCharId + " mời GD (K" + TileMap.zoneID + ")")
                    : ("Đợi #" + _active.PartnerCharId + " K" + TileMap.zoneID);
                return;
            }

            // Acc Chuyển — KHÓA CỨNG CHARID: chỉ tìm nhân vật bằng đúng PartnerCharId (tuyệt đối không fallback tìm theo tên)
            Char partner = GameScr.findCharInMap(_active.PartnerCharId);
            if (partner == null) { _partnerSeenAt = 0; _status = "Đợi #" + _active.PartnerCharId + " K" + TileMap.zoneID; return; }
            if (_partnerSeenAt == 0) _partnerSeenAt = now;
            if (!_sentArrived) { _sentArrived = true; _bridge.SendTradeProgress(_active.SessionId, "arrived", 0, null, 0, 0, 0, 0, 0, 0, 0, ""); }

            int partnerFloorY = TileMap.pxh > 48 ? GameOps.FindFloorY(partner.cx, System.Math.Max(24, partner.cy)) : partner.cy;
            var (dstX, dstY, waitLanding) = ComputeApproachTarget(partner.cx, partner.cy, partnerFloorY, partner.isTeleport, now - _partnerSeenAt);
            if (me != null && (System.Math.Abs(me.cx - dstX) > 35 || System.Math.Abs(me.cy - dstY) > 35))
            {
                if (now - _lastTeleAt >= 200L) { _lastTeleAt = now; GameOps.TeleportTo(dstX, dstY, snapFloor: false, maxHopPx: 96); }
                _status = "Áp sát #" + partner.charID;
                return;
            }
            if (waitLanding)
            {
                _status = "Chờ #" + partner.charID + " hạ cánh...";
                return;
            }
            if (me != null && (me.cx != me.cxSend || me.cy != me.cySend))
            {
                try { Service.gI().charMove(); } catch { }
            }
            if (now - _lastInviteAt >= 2500L)
            {
                _lastInviteAt = now;
                Service.gI().giaodich(0, _active.PartnerCharId, -1, -1);
                if (!_sentInvited) { _sentInvited = true; _bridge.SendTradeProgress(_active.SessionId, "invited", 0, null, 0, 0, 0, 0, 0, 0, 0, ""); }
            }
            _status = "Mời GD #" + _active.PartnerCharId;
        }

        private void TickPutItems(long now)
        {
            if (!IsTradePanelOpen()) { if (now - _panelOpenedAt > 3000L) Abort("Bảng GD đóng bất ngờ", true); return; }
            if (_putCursor >= _putSlots.Count)
            {
                // Chờ 350ms sau lần bỏ cuối để kịp nhận gói cmd -86 action=2 từ chối ô (nếu có)
                if (_lastPutAt > 0 && now - _lastPutAt < 350L) return;
                int validPut = 0;
                for (int i = 0; i < _putSentUi.Count; i++)
                    if (!_rejectedSlots.Contains(_putSentUi[i])) validPut++;
                if (validPut == 0)
                {
                    Abort("Toàn bộ vật phẩm bị server từ chối GD", true);
                    return;
                }
                _bridge.SendTradeProgress(_active.SessionId, "items_put", _putQtyTotal, null, 0, 0, 0, 0, 0, 0, 0, "");
                SetSub(GomTradeSubState.WaitLockAndVerify, "Đã bỏ " + validPut + " ô -> Khóa GD");
                return;
            }
            if (now - _lastPutAt < 350L) return;
            Item[] bag = GameOps.Me?.arrItemBag;
            if (bag == null) return;
            var (arrIdx, uiIdx) = _putSlots[_putCursor++];
            if (_rejectedSlots.Contains(uiIdx)) return;
            if (arrIdx < 0 || arrIdx >= bag.Length || bag[arrIdx]?.template == null) return;
            if (!GomInventory.IsTarget(bag[arrIdx].template.id, _active.TargetItemIds)) return;
            int displayQty = System.Math.Max(1, bag[arrIdx].quantity);
            // Khớp 1-1 Panel.cs:9268-9279 (đồ lẻ/không xếp chồng quantity <= 1 gửi wireQty = 0; đồ xếp chồng gửi nguyên quantity)
            int wireQty = bag[arrIdx].quantity > 1 ? bag[arrIdx].quantity : 0;
            _lastPutAt = now;
            _putSentUi.Add(uiIdx);
            _putQtyTotal += displayQty;
            Service.gI().giaodich(2, -1, uiIdx, wireQty);
            _status = "Bỏ ô " + _putSentUi.Count + "/" + _putSlots.Count + " (ID " + bag[arrIdx].template.id + " x" + displayQty + ")";
        }

        private void TickWaitLockAndVerify(long now)
        {
            if (!IsTradePanelOpen()) { if (now - _panelOpenedAt > 3000L) Abort("Bảng GD đóng trước khi khóa", true); return; }
            bool partnerLocked = _friendLocked || (GameCanvas.panel?.isFriendLock == true) || (GameCanvas.panel2?.isFriendLock == true);
            if (!_sentLock)
            {
                if (!_active.IsGiver)
                {
                    // Acc Nhận chỉ khóa SAU KHI đối tác đã khóa và kiểm tra 100% vật phẩm khớp TargetItemIds
                    if (!partnerLocked) { _status = "Chờ #" + _active.PartnerCharId + " bỏ đồ & khóa GD"; return; }
                    if (!VerifyCurrentFriendOffer(out string preErr)) { Abort(preErr, true); return; }
                }
                else if (now - _subEnteredAt < 350L) return;
                _sentLock = true;
                _lockSentAt = now;
                if (GameCanvas.panel != null) GameCanvas.panel.isLock = true;
                Service.gI().giaodich(5, -1, -1, -1);
                _bridge.SendTradeProgress(_active.SessionId, "locked", _putQtyTotal, null, 0, 0, 0, 0, 0, 0, 0, "");
                _status = "Đã khóa GD — chờ đối tác";
                return;
            }
            if (!partnerLocked) return;
            if (!_sentConfirm && now - _lockSentAt >= 300L)
            {
                if (!_active.IsGiver && !VerifyCurrentFriendOffer(out string err))
                {
                    Abort(err, true);
                    return;
                }
                _sentConfirm = true;
                if (GameCanvas.panel != null) GameCanvas.panel.isAccept = true;
                Service.gI().giaodich(7, -1, -1, -1);
                _bridge.SendTradeProgress(_active.SessionId, "confirmed", _putQtyTotal, null, 0, 0, 0, 0, 0, 0, 0, "");
                SetSub(GomTradeSubState.WaitComplete, "Đã xác nhận GD");
            }
        }

        private bool VerifyCurrentFriendOffer(out string err)
        {
            MyVector v = (GameCanvas.panel2?.vFriendGD != null && GameCanvas.panel2.vFriendGD.size() > 0) ? GameCanvas.panel2.vFriendGD : GameCanvas.panel?.vFriendGD;
            var list = new List<(int, int)>();
            if (v != null)
                for (int i = 0; i < v.size(); i++)
                    if (v.elementAt(i) is Item it && it.template != null) list.Add((it.template.id, it.quantity));
            return VerifyOfferMultiPure(_active.TargetItemIds, list.ToArray(), out _, out err);
        }

        private void TickVerifyResult(long now, GomRuntimeConfig cfg)
        {
            var bagAfterMap = GomInventory.SnapshotBagCounts(GameOps.Me?.arrItemBag, _active.TargetItemIds);
            var items = GomInventory.DiffTransferred(_bagBeforeMap, bagAfterMap, _active.IsGiver, out int delta);
            GomInventory.CountMatched(GameOps.Me?.arrItemBag, _active.TargetItemIds, out int bagQty, out int bagSlots);
            GomInventory.CountMatched(GameOps.Me?.arrItemBox, _active.TargetItemIds, out int boxQty, out int boxSlots);
            int bagFree = GomInventory.CountFreeSlots(GameOps.Me?.arrItemBag);
            int boxFree = GomInventory.CountFreeSlots(GameOps.Me?.arrItemBox);

            long minWait = _active.IsGiver ? 450L : 1100L;
            long maxWait = _active.IsGiver ? 1500L : 1900L;
            if (now - _tradeClosedAt < minWait) return;
            if (delta == 0 && now - _tradeClosedAt < maxWait) return;

            if (delta > 0)
            {
                _bridge.SendTradeProgress(
                    _active.SessionId, "completed", delta, items,
                    _active.IsGiver ? bagQty : 0, _active.IsGiver ? boxQty : 0, _active.IsGiver ? bagFree : 0,
                    _active.IsGiver ? 0 : bagQty, _active.IsGiver ? 0 : boxQty, _active.IsGiver ? 0 : bagFree, _active.IsGiver ? 0 : boxFree,
                    "Hoàn tất GD gom vật phẩm",
                    _active.IsGiver ? bagSlots : 0, _active.IsGiver ? boxSlots : 0, _active.IsGiver ? 0 : bagSlots);
                _bridge.SendInventorySynced(false, false, "trade_completed", cfg);
                _status = "GD xong (" + delta + " món)";
            }
            else _bridge.SendTradeProgress(_active.SessionId, "cancelled", 0, null, 0, 0, 0, 0, 0, 0, 0, "Không đổi tồn kho sau GD");
            Clear(false);
        }

        private static bool IsTradePanelOpen() => GameCanvas.panel != null && GameCanvas.panel.isShow && GameCanvas.panel.type == Panel.TYPE_GIAODICH;

        private static void ForceClosePanel(bool sendCancel)
        {
            if (IsTradePanelOpen())
            {
                if (sendCancel) try { Service.gI().giaodich(3, -1, -1, -1); } catch { }
                try { GameCanvas.panel.hide(); } catch { }
            }
            try { GameCanvas.endDlg(); } catch { }
        }

        private void SetSub(GomTradeSubState next, string status) { _sub = next; _subEnteredAt = Environment.TickCount64; _status = status; }

        private void Clear(bool closePanel)
        {
            if (closePanel) ForceClosePanel(true);
            _active = null;
            _sub = GomTradeSubState.Idle;
            _panelOpenedAt = _tradeClosedAt = _arrivedHomeAt = _lastChestProgressAt = _zoneSwAt = _partnerSeenAt = _teleportStuckSinceAt = 0;
            _lastChestSig = default;
            _sentArrived = _sentInvited = _sentLock = _sentConfirm = _friendLocked = _zoneLockedSent = _waitingZoneList = _chestMenuSent = false;
            _chestLastSlot = -1;
            _chestSlotTries = 0;
            _pendingPickZone = -1;
            _putSlots.Clear();
            _putSentUi.Clear();
            _rejectedSlots.Clear();
            _chestSkipSlots.Clear();
        }
    }
}
