package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"auto-gom-vp/internal/store"
)

func TestHTTPBootstrapImportLockAndCSV(t *testing.T) {
	dir := t.TempDir()
	st, err := store.New(dir)
	if err != nil {
		t.Fatal(err)
	}
	app := NewApp(st, dir, nil)
	defer app.Shutdown()
	h := app.BuildHandler()

	// 1. Import 1 Receiver + 2 Senders
	body1, _ := json.Marshal(ImportAccountsRequest{
		Raw: "kho1|pass1|sv7\n", Role: "receiver", DefaultSv: "sv7", LockedCharID: 777888,
	})
	rec1 := httptest.NewRecorder()
	h.ServeHTTP(rec1, httptest.NewRequest(http.MethodPost, "/api/accounts/import", bytes.NewReader(body1)))
	if rec1.Code != 200 {
		t.Fatalf("import receiver failed: %d %s", rec1.Code, rec1.Body.String())
	}

	body2, _ := json.Marshal(ImportAccountsRequest{
		Raw: "send1|p1|7\nsend2|p2|sv7\n", Role: "sender", DefaultSv: "sv1",
	})
	rec2 := httptest.NewRecorder()
	h.ServeHTTP(rec2, httptest.NewRequest(http.MethodPost, "/api/accounts/import", bytes.NewReader(body2)))
	if rec2.Code != 200 {
		t.Fatalf("import senders failed: %d %s", rec2.Code, rec2.Body.String())
	}

	// 2. Save settings with range text "457, 14-16"
	cfgReq := `{"target_item_ids_text":"457, 14-16","scan_box":true,"auto_store_box":true,"strict_char_id_lock":true,"meet_map_id":5,"meet_zone_id":-1,"max_tabs":12}`
	rec3 := httptest.NewRecorder()
	h.ServeHTTP(rec3, httptest.NewRequest(http.MethodPost, "/api/settings/save", strings.NewReader(cfgReq)))
	if rec3.Code != 200 {
		t.Fatalf("save settings failed: %d %s", rec3.Code, rec3.Body.String())
	}

	// 3. Bootstrap check
	rec4 := httptest.NewRecorder()
	h.ServeHTTP(rec4, httptest.NewRequest(http.MethodGet, "/api/bootstrap", nil))
	if rec4.Code != 200 {
		t.Fatalf("bootstrap failed: %d", rec4.Code)
	}
	var boot BootstrapPayload
	if err := json.Unmarshal(rec4.Body.Bytes(), &boot); err != nil {
		t.Fatal(err)
	}
	if len(boot.Rows) != 3 {
		t.Fatalf("expected 3 rows, got %d", len(boot.Rows))
	}
	if len(boot.Settings.TargetItemIDs) != 4 || boot.Settings.TargetItemIDs[0] != 14 || boot.Settings.TargetItemIDs[3] != 457 {
		t.Fatalf("unexpected target_item_ids: %v", boot.Settings.TargetItemIDs)
	}
	if boot.Summary.ReceiversLocked != 1 {
		t.Fatalf("expected 1 locked receiver, got %d", boot.Summary.ReceiversLocked)
	}

	// 4. CSV export
	rec5 := httptest.NewRecorder()
	h.ServeHTTP(rec5, httptest.NewRequest(http.MethodGet, "/api/history/export.csv", nil))
	if rec5.Code != 200 || !strings.Contains(rec5.Body.String(), "CharID_Nhan") {
		t.Fatalf("unexpected csv response: %d %s", rec5.Code, rec5.Body.String())
	}
}

func TestEndToEndTCPSocketTradeFlowAndCSV(t *testing.T) {
	dir := t.TempDir()
	st, err := store.New(dir)
	if err != nil {
		t.Fatal(err)
	}
	// Reserve an ephemeral free port for Socket IPC
	probeLn, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	ipcPort := probeLn.Addr().(*net.TCPAddr).Port
	_ = probeLn.Close()

	cfg := st.GetSettings()
	cfg.SocketPort = ipcPort
	cfg.TargetItemIDs = []int{457}
	if _, err := st.SaveSettings(cfg); err != nil {
		t.Fatal(err)
	}

	app := NewApp(st, dir, nil)
	if err := app.Start(); err != nil {
		t.Fatal(err)
	}
	defer app.Shutdown()

	h := app.BuildHandler()
	if _, err := app.ImportAccounts(ImportAccountsRequest{Raw: "kho_e2e|pw|sv7\n", Role: "receiver", DefaultSv: "sv7"}); err != nil {
		t.Fatal(err)
	}
	if _, err := app.ImportAccounts(ImportAccountsRequest{Raw: "send_e2e|pw|sv7\n", Role: "sender", DefaultSv: "sv7"}); err != nil {
		t.Fatal(err)
	}
	accs := st.GetAccounts()
	var recvID, sendID string
	for _, a := range accs {
		if a.Role == "receiver" {
			recvID = a.ID
		} else {
			sendID = a.ID
		}
	}

	dial := func() (net.Conn, *bufio.Reader) {
		c, err := net.DialTimeout("tcp", fmt.Sprintf("127.0.0.1:%d", ipcPort), 2*time.Second)
		if err != nil {
			t.Fatalf("dial ipc: %v", err)
		}
		_ = c.SetDeadline(time.Now().Add(5 * time.Second))
		return c, bufio.NewReader(c)
	}
	readCmd := func(r *bufio.Reader, want string) map[string]interface{} {
		for i := 0; i < 8; i++ {
			line, err := r.ReadString('\n')
			if err != nil {
				t.Fatalf("read %s: %v", want, err)
			}
			var m map[string]interface{}
			if json.Unmarshal([]byte(line), &m) == nil && m["cmd"] == want {
				return m
			}
		}
		t.Fatalf("did not receive cmd %s", want)
		return nil
	}

	rc, rr := dial()
	defer rc.Close()
	sc, sr := dial()
	defer sc.Close()

	_, _ = fmt.Fprintf(rc, `{"type":"hello","account_id":%q,"username":"kho_e2e","role":"receiver","pid":101}`+"\n", recvID)
	readCmd(rr, "config_sync")
	_, _ = fmt.Fprintf(rc, `{"type":"inventory_synced","account_id":%q,"username":"kho_e2e","payload":{"char_id":555001,"char_name":"KhoE2E","bag_free":12,"box_free":20}}`+"\n", recvID)

	_, _ = fmt.Fprintf(sc, `{"type":"hello","account_id":%q,"username":"send_e2e","role":"sender","pid":102}`+"\n", sendID)
	readCmd(sr, "config_sync")
	_, _ = fmt.Fprintf(sc, `{"type":"inventory_synced","account_id":%q,"username":"send_e2e","payload":{"char_id":666001,"char_name":"SendE2E","bag_matched_qty":25,"bag_matched_slots":1,"bag_free":10,"box_free":10}}`+"\n", sendID)

	// Both sides MUST receive trade_assign with strict locked partner_char_id
	gAssign := readCmd(sr, "trade_assign")
	rAssign := readCmd(rr, "trade_assign")
	gData := gAssign["data"].(map[string]interface{})
	rData := rAssign["data"].(map[string]interface{})
	if int(gData["partner_char_id"].(float64)) != 555001 || int(rData["partner_char_id"].(float64)) != 666001 {
		t.Fatalf("strict partner_char_id mismatch: giver=%v recv=%v", gData, rData)
	}
	sid := gData["session_id"].(string)

	// Receiver locks zone 7 -> Sender must receive trade_zone_update(7)
	_, _ = fmt.Fprintf(rc, `{"type":"meet_zone_locked","account_id":%q,"username":"kho_e2e","payload":{"session_id":%q,"meet_map_id":5,"meet_zone_id":7,"zone_players":1,"zone_max":15}}`+"\n", recvID, sid)
	zu := readCmd(sr, "trade_zone_update")
	if int(zu["data"].(map[string]interface{})["meet_zone_id"].(float64)) != 7 {
		t.Fatalf("expected zone 7 update, got %v", zu)
	}

	// Sender completes trade (25 -> 0 remaining) -> must receive post_trade_action done_stop
	_, _ = fmt.Fprintf(sc, `{"type":"trade_progress","account_id":%q,"username":"send_e2e","payload":{"session_id":%q,"stage":"completed","actual_qty":25,"transferred_items":[{"item_id":457,"name":"Thoi Vang","qty":25}],"giver_after_bag_qty":0,"giver_after_box_qty":0,"giver_bag_free":11}}`+"\n", sendID, sid)
	pta := readCmd(sr, "post_trade_action")
	if pta["data"].(map[string]interface{})["action"] != "done_stop" {
		t.Fatalf("expected done_stop, got %v", pta)
	}

	// Verify HTTP bootstrap & CSV reflect auto-locked CharID 555001 + 25 collected
	recB := httptest.NewRecorder()
	h.ServeHTTP(recB, httptest.NewRequest(http.MethodGet, "/api/bootstrap", nil))
	var boot BootstrapPayload
	_ = json.Unmarshal(recB.Body.Bytes(), &boot)
	if boot.Summary.TotalItemsCollected != 25 || boot.Summary.ReceiversLocked != 1 || boot.Summary.SendersDone != 1 {
		t.Fatalf("unexpected E2E summary: %+v", boot.Summary)
	}
	recCSV := httptest.NewRecorder()
	h.ServeHTTP(recCSV, httptest.NewRequest(http.MethodGet, "/api/history/export.csv", nil))
	if !strings.Contains(recCSV.Body.String(), "555001") || !strings.Contains(recCSV.Body.String(), "Thoi Vang") {
		t.Fatalf("expected E2E trade in CSV, got: %s", recCSV.Body.String())
	}
}
