package manager

import (
	"fmt"
	"strings"

	"auto-gom-vp/internal/captcha"
	"auto-gom-vp/internal/model"
	"auto-gom-vp/internal/socket"
)

func (m *Manager) canAcceptHello(accountID, username, role string, pid int, sig string) bool {
	_, ok := m.store.GetAccountByID(accountID)
	return ok
}

func (m *Manager) onHello(accountID, username, role string, pid int, sig string) {
	acc, ok := m.store.GetAccountByID(accountID)
	if !ok {
		return
	}
	m.mu.Lock()
	rt, exists := m.runtimes[accountID]
	if !exists {
		rt = &model.AccountRuntime{AccountID: accountID, StartedAt: model.NowMillis()}
		m.runtimes[accountID] = rt
	}
	rt.Running = true
	rt.Connected = true
	if pid > 0 {
		rt.PID = pid
	}
	rt.LastHeartbeat = model.NowMillis()
	rt.StatusText = "Đã kết nối IPC — chờ đồng bộ túi/rương..."
	m.mu.Unlock()

	if acc.Role == model.RoleReceiver {
		m.trade.OnReceiverConnected(acc)
	}
	cfg := m.store.GetSettings()
	_ = m.hub.Send(accountID, socket.ServerCmd{
		Cmd: "config_sync",
		Data: map[string]interface{}{
			"role":           acc.Role,
			"locked_char_id": acc.LockedCharID,
			"settings":       cfg,
		},
	})
	m.notifyUI()
}

func (m *Manager) onTelemetry(accountID string, t socket.TelemetryPayload) {
	m.mu.Lock()
	rt, ok := m.runtimes[accountID]
	if !ok {
		rt = &model.AccountRuntime{AccountID: accountID, Running: true}
		m.runtimes[accountID] = rt
	}
	rt.Connected = true
	rt.LastHeartbeat = model.NowMillis()
	if t.CharID > 0 {
		rt.CharID = t.CharID
	}
	if t.CharName != "" {
		rt.CharName = t.CharName
	}
	rt.Gender = t.Gender
	rt.MapID = t.MapID
	rt.MapName = t.MapName
	rt.ZoneID = t.ZoneID
	rt.ZonePlayers = t.ZonePlayers
	rt.ZoneMax = t.ZoneMax
	rt.CX = t.CX
	rt.CY = t.CY
	rt.HP = t.HP
	rt.HPMax = t.HPMax
	rt.MP = t.MP
	rt.MPMax = t.MPMax
	rt.Gold = t.Gold
	rt.BagUsed = t.BagUsed
	rt.BagMax = t.BagMax
	rt.BagFree = t.BagFree
	rt.BoxUsed = t.BoxUsed
	rt.BoxMax = t.BoxMax
	rt.BoxFree = t.BoxFree
	rt.BagMatchedQty = t.BagMatchedQty
	rt.BagMatchedSlots = t.BagMatchedSlots
	rt.BoxMatchedQty = t.BoxMatchedQty
	rt.BoxMatchedSlots = t.BoxMatchedSlots
	rt.MatchedItems = append([]model.ItemCount(nil), t.MatchedItems...)
	rt.FSMState = t.FSMState
	rt.StatusText = t.StatusText
	rt.Paused = t.Paused
	rt.BlackScreen = t.BlackScreen
	if t.ActiveProxy != "" {
		rt.ActiveProxy = t.ActiveProxy
	}
	m.mu.Unlock()
	m.notifyUI()
}

func (m *Manager) onTradeRequest(accountID string, req socket.TradeRequestPayload) {
	acc, ok := m.store.GetAccountByID(accountID)
	if !ok {
		return
	}
	effs := m.trade.EnqueueRequest(acc, req, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
}

func (m *Manager) onMeetZoneLocked(accountID string, z socket.MeetZoneLockedPayload) {
	effs := m.trade.OnMeetZoneLocked(accountID, z, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
}

func (m *Manager) onMeetZoneFailed(accountID string, f socket.MeetZoneFailedPayload) {
	effs := m.trade.OnMeetZoneFailed(accountID, f, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
}

func (m *Manager) onTradeProgress(accountID string, p socket.TradeProgressPayload) {
	effs := m.trade.OnTradeProgress(accountID, p, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
}

func (m *Manager) onInventorySynced(accountID string, inv socket.InventorySyncedPayload) {
	acc, ok := m.store.GetAccountByID(accountID)
	if !ok {
		return
	}
	effs := m.trade.OnInventorySynced(acc, inv, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
}

func (m *Manager) onEvent(accountID string, e socket.EventPayload) {
	acc, _ := m.store.GetAccountByID(accountID)
	kind := strings.ToLower(strings.TrimSpace(e.Kind))
	level := "INFO"
	switch kind {
	case "fatal_error":
		level = "ERR"
		m.mu.Lock()
		if rt, ok := m.runtimes[accountID]; ok {
			rt.LastError = e.Message
			rt.StatusText = e.Message
		}
		m.mu.Unlock()
	case "stuck", "bag_blocked_full", "maint_notice", "server_maintenance":
		level = "WARN"
	case "login_heartbeat":
		m.mu.Lock()
		if rt, ok := m.runtimes[accountID]; ok {
			rt.StatusText = e.Message
			rt.LastHeartbeat = model.NowMillis()
		}
		m.mu.Unlock()
		m.notifyUI()
		return
	}
	m.addLog(level, accountID, acc.Username, acc.Server, e.Message)
}

func (m *Manager) onCaptcha(accountID string, req socket.CaptchaPayload) {
	cfg := m.store.GetSettings()
	if !cfg.CaptchaAutoSolve || strings.TrimSpace(cfg.CaptchaAPIKey) == "" {
		return
	}
	go func() {
		ans, _, err := captcha.SolveBase64(m.ctx, cfg.CaptchaURL, cfg.CaptchaAPIKey, req.ImageB64)
		if err != nil {
			acc, _ := m.store.GetAccountByID(accountID)
			m.addLog("WARN", accountID, acc.Username, acc.Server, "Giải Captcha lỗi: "+err.Error())
			return
		}
		_ = m.hub.Send(accountID, socket.ServerCmd{
			Cmd: "captcha_answer",
			Data: map[string]string{
				"request_id": req.RequestID,
				"answer":     ans,
			},
		})
	}()
}

func (m *Manager) onDisconnect(accountID string) {
	m.mu.Lock()
	if rt, ok := m.runtimes[accountID]; ok {
		rt.Connected = false
		rt.ActiveSessionID = ""
		if rt.Running && rt.Headless {
			rt.StatusText = "Mất kết nối IPC..."
		}
	}
	m.mu.Unlock()
	effs := m.trade.OnDisconnect(accountID, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
	m.notifyUI()
}

func (m *Manager) onSwarmSessionExit(accountID, reason string) {
	m.mu.Lock()
	if rt, ok := m.runtimes[accountID]; ok && rt.Headless {
		rt.Running = false
		rt.Connected = false
		rt.PID = 0
		rt.ActiveSessionID = ""
		rt.FSMState = "STOPPED"
		if reason != "" {
			rt.StatusText = fmt.Sprintf("Đã dừng (%s)", reason)
		}
	}
	m.mu.Unlock()
	effs := m.trade.OnDisconnect(accountID, m.store.GetAccounts(), m.store.GetSettings())
	m.applyEffects(effs)
	m.notifyUI()
}
