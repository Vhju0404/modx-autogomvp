using System;
using System.Text.Json;
using Mod.Core;
using ModKit;

namespace Mod.Gom
{
    /// <summary>
    /// Điều phối tổng phía Client .NET 10 cho Auto Gom Vật Phẩm Theo ID (2 vai: receiver | sender).
    /// </summary>
    public sealed class GomEngine
    {
        private readonly GomBridge _bridge;
        public GomRuntimeConfig Config = new GomRuntimeConfig();
        public readonly GomTradeEngine Trade;

        public string FsmState { get; private set; } = "INIT";
        public string StatusText { get; private set; } = "Khởi tạo...";

        private bool _initialSyncSent;
        private bool _seenBoxNonNull;
        private bool _syncRequested;
        private bool _captchaRetryRequested;
        private long _inGameSinceMs;
        private long _lastSyncAt;
        private long _lastReviveAt;
        private long _lastBeanAt;
        private long _doneStopAt;

        public GomEngine(GomBridge bridge)
        {
            _bridge = bridge;
            Trade = new GomTradeEngine(bridge);
        }

        public bool ConsumeCaptchaRetryRequested()
        {
            if (!_captchaRetryRequested) return false;
            _captchaRetryRequested = false;
            return true;
        }

        public void ApplyConfigJson(JsonElement data)
        {
            var prevIds = new System.Collections.Generic.List<int>(Config.TargetItemIds);
            bool prevScanBox = Config.ScanBox;
            Config.ApplyJson(data);
            ModConfig.GameSpeed = Config.GameSpeed;
            _captchaRetryRequested = true;

            bool changed = prevScanBox != Config.ScanBox || prevIds.Count != Config.TargetItemIds.Count;
            if (!changed)
            {
                for (int i = 0; i < prevIds.Count; i++)
                    if (prevIds[i] != Config.TargetItemIds[i]) { changed = true; break; }
            }
            if (changed || !Trade.IsActive) _syncRequested = true;
        }

        public bool HasPendingDoneStop => _doneStopAt > 0;

        public void AssignTrade(GomTradeAssignment a)
        {
            _doneStopAt = 0;
            Trade.Assign(a, Config);
        }

        public void HandlePostTradeAction(string action)
        {
            if (action == "done_stop" || action == "sleep")
            {
                SetState("DONE", "Hoàn tất — đóng tab");
                _doneStopAt = Environment.TickCount64 + 700L;
            }
            else if (action == "stay_for_next")
            {
                SetState("WAITING_NEXT", "Đợi lượt GD kế tiếp...");
            }
            else
            {
                SetState("STANDBY", "Sẵn sàng gom vật phẩm");
            }
        }

        public void RequestInventorySync() => _syncRequested = true;
        public void OnZoneListReceived() => Trade.OnZoneListReceived();

        public void OnDisconnected()
        {
            _initialSyncSent = false;
            _seenBoxNonNull = false;
            _syncRequested = false;
            _inGameSinceMs = 0;
            _doneStopAt = 0;
            Trade.OnCancelCommand("", "Mất kết nối máy chủ");
        }

        public void Tick(long now)
        {
            if (_doneStopAt > 0 && now >= _doneStopAt)
            {
                try { GameApplication.exit(); } catch { }
                return;
            }
            if (!GameOps.InGame)
            {
                _inGameSinceMs = 0;
                SetState("LOGIN", "Đang đăng nhập...");
                return;
            }
            if (_inGameSinceMs == 0) _inGameSinceMs = now;
            if (Config.Paused)
            {
                SetState("PAUSED", "Đang tạm dừng");
                return;
            }

            Char me = GameOps.Me;
            if (me == null) return;

            // Survival(20): Chết về nhà miễn phí; HP thấp ăn đậu
            if (me.isDie || me.cHP <= 0)
            {
                if (now - _lastReviveAt >= 2000L)
                {
                    _lastReviveAt = now;
                    try { Service.gI().returnTownFromDead(); } catch { }
                }
                SetState("REVIVE", "Về nhà hồi sinh miễn phí...");
                return;
            }
            if (me.cHPFull > 0 && me.cHP * 100 / me.cHPFull < 25 && now - _lastBeanAt >= 4000L)
            {
                _lastBeanAt = now;
                try { GameScr.gI()?.doUseHP(); } catch { }
            }

            // Tự quét Hành trang + Rương sau khi IPC đã kết nối & nhận đủ cmd -36 (arrItemBag) + cmd -35 (arrItemBox, hoặc chờ tối đa 3s sau khi vào world)
            if (_bridge.IsConnected && me.charID > 0 && !Char.isLoadingMap)
            {
                bool boxReady = me.arrItemBox != null || (_inGameSinceMs > 0 && now - _inGameSinceMs >= 3000L);
                bool needInit = !_initialSyncSent && me.arrItemBag != null && boxReady;
                if (_initialSyncSent && !_seenBoxNonNull && me.arrItemBox != null)
                {
                    _seenBoxNonNull = true;
                    _syncRequested = true;
                }
                if (needInit || (_syncRequested && now - _lastSyncAt >= 1200L))
                {
                    _initialSyncSent = true;
                    if (me.arrItemBox != null) _seenBoxNonNull = true;
                    _syncRequested = false;
                    _lastSyncAt = now;
                    GomInventory.CountMatched(me.arrItemBag, Config.TargetItemIds, out int bq, out _);
                    GomInventory.CountMatched(me.arrItemBox, Config.TargetItemIds, out int xq, out _);
                    int bagFree = GomInventory.CountFreeSlots(me.arrItemBag);
                    bool blocked = !Config.IsReceiver && Config.ScanBox && bq == 0 && xq > 0 && bagFree == 0;
                    _bridge.SendInventorySynced(false, blocked, needInit ? "initial_sync" : "resync", Config);
                }
            }

            // Task(80): Chạy TradeEngine gom vật phẩm 1-1
            Trade.Tick(now, Config);
            if (Trade.IsActive)
            {
                string tag = Trade.SubState == GomTradeSubState.PrepHome ? "PREP_HOME"
                    : (Trade.SubState == GomTradeSubState.NavMeetMap || Trade.SubState == GomTradeSubState.FindOrJoinZone ? "MEET_NAV" : "TRADE_EXEC");
                SetState(tag, Trade.StatusText);
                return;
            }

            // Idle(100): Acc Nhận chủ động đứng ở điểm hẹn chờ gom; Acc Chuyển chờ QLTK phân lượt
            if (Config.IsReceiver)
            {
                if (TileMap.mapID != Config.MeetMapId && me.charID > 0)
                {
                    if (!MapRouter.Instance.IsBusy) MapRouter.Instance.GoTo(Config.MeetMapId);
                    SetState("MEET_NAV", "Di chuyển tới điểm hẹn M" + Config.MeetMapId);
                }
                else
                {
                    Trade.EnsureGroundedIdle(now);
                    SetState("STANDBY", "Đứng kho chờ gom (CharID #" + me.charID + ")");
                }
            }
            else
            {
                Trade.EnsureGroundedIdle(now);
                GomInventory.CountMatched(me.arrItemBag, Config.TargetItemIds, out int bq, out _);
                GomInventory.CountMatched(me.arrItemBox, Config.TargetItemIds, out int xq, out _);
                SetState("QUEUE_WAIT", "Chờ lượt xả đồ (túi:" + bq + " · rương:" + xq + ")");
            }
        }

        private void SetState(string state, string text)
        {
            FsmState = state;
            StatusText = text ?? "";
        }
    }
}
