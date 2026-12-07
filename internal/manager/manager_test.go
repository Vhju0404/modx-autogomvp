package manager

import (
	"testing"

	"auto-gom-vp/internal/model"
	"auto-gom-vp/internal/socket"
	"auto-gom-vp/internal/store"
)

func TestManagerApplyAutoLockAndMismatch(t *testing.T) {
	dir := t.TempDir()
	st, err := store.New(dir)
	if err != nil {
		t.Fatal(err)
	}
	recv, err := st.UpsertAccount(model.Account{
		Username: "kho_main", Password: "123", Role: model.RoleReceiver, Server: "sv7", Enabled: true,
	})
	if err != nil {
		t.Fatal(err)
	}

	mgr := New(st, dir, nil)
	defer mgr.cancel()

	// First sync auto-locks CharID #555444
	mgr.onInventorySynced(recv.ID, socket.InventorySyncedPayload{
		CharID: 555444, CharName: "KhoBoss", BagFree: 15, BoxFree: 20,
	})
	got, ok := st.GetAccountByID(recv.ID)
	if !ok || got.LockedCharID != 555444 || got.CharIDMismatch {
		t.Fatalf("expected auto-locked CharID 555444, got %+v", got)
	}

	// Second sync with WRONG CharID #666777 triggers hard mismatch flag
	mgr.onInventorySynced(recv.ID, socket.InventorySyncedPayload{
		CharID: 666777, CharName: "FakeChar", BagFree: 15, BoxFree: 20,
	})
	got2, _ := st.GetAccountByID(recv.ID)
	if !got2.CharIDMismatch {
		t.Fatalf("expected CharIDMismatch=true when live CharID != LockedCharID")
	}
}
