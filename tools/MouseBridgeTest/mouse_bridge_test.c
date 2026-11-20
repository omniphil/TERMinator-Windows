/*
 * mouse_bridge_test.c -- checks native/mouse_bridge.c without a connection: the report encoding against the
 * vectors SyncTERM's fill_mevent() gives, and the mode tracking against term.c's mouse_state_change().
 * Not part of the DLL build. With MinGW, from this folder:
 *   gcc -Wall -Wextra -DMOUSE_BRIDGE_TEST -I../../native mouse_bridge_test.c -o mouse_bridge_test.exe
 */
#include "../../native/mouse_bridge.c"

static int fails, checks;

static void expect(const char *what, int mode, int sgr, int kind, int button, int x, int y, const char *want)
{
	char buf[32];
	int  n = mouse_encode(buf, sizeof(buf), mode, sgr, kind, button, x, y);
	int  wantn = want ? (int)strlen(want) : 0;
	checks++;
	if (n != wantn || (n > 0 && memcmp(buf, want, (size_t)n) != 0)) {
		fails++;
		printf("FAIL %s: got %d bytes\n", what, n);
	}
}

static void expect_state(const char *what, int mode, int sgr)
{
	checks++;
	if (g_mode != mode || (g_sgr != 0) != (sgr != 0)) {
		fails++;
		printf("FAIL %s: mode %ld sgr %ld, want %d %d\n", what, (long)g_mode, (long)g_sgr, mode, sgr);
	}
}

int main(void)
{
	/* Off: nothing is ever reported */
	expect("off press", MOUSE_MODE_OFF, 1, MOUSE_PRESS, 0, 1, 1, NULL);

	/* Normal tracking (1000), classic coordinates */
	expect("1000 press", MOUSE_MODE_NORMAL, 0, MOUSE_PRESS, 0, 1, 1, "\x1b[M !!");
	expect("1000 release", MOUSE_MODE_NORMAL, 0, MOUSE_RELEASE, 0, 1, 1, "\x1b[M#!!");
	expect("1000 right press", MOUSE_MODE_NORMAL, 0, MOUSE_PRESS, 2, 80, 25, "\x1b[M\"p9");
	expect("1000 wheel up", MOUSE_MODE_NORMAL, 0, MOUSE_PRESS, MOUSE_WHEEL_UP, 5, 3, "\x1b[M`%#");
	expect("1000 wheel down", MOUSE_MODE_NORMAL, 0, MOUSE_PRESS, MOUSE_WHEEL_DOWN, 5, 3, "\x1b[Ma%#");
	expect("1000 wheel release", MOUSE_MODE_NORMAL, 0, MOUSE_RELEASE, MOUSE_WHEEL_UP, 5, 3, NULL);
	expect("1000 move", MOUSE_MODE_NORMAL, 0, MOUSE_MOVE, 0, 5, 3, NULL);
	expect("classic cap", MOUSE_MODE_NORMAL, 0, MOUSE_PRESS, 0, 300, 400, "\x1b[M \xff\xff");

	/* SGR (1006) */
	expect("sgr press", MOUSE_MODE_NORMAL, 1, MOUSE_PRESS, 0, 1, 1, "\x1b[<0;1;1M");
	expect("sgr release keeps button", MOUSE_MODE_NORMAL, 1, MOUSE_RELEASE, 2, 10, 5, "\x1b[<2;10;5m");
	expect("sgr middle", MOUSE_MODE_NORMAL, 1, MOUSE_PRESS, 1, 132, 60, "\x1b[<1;132;60M");
	expect("sgr wheel down", MOUSE_MODE_NORMAL, 1, MOUSE_PRESS, MOUSE_WHEEL_DOWN, 80, 25, "\x1b[<65;80;25M");
	expect("sgr big coords", MOUSE_MODE_NORMAL, 1, MOUSE_PRESS, 0, 300, 400, "\x1b[<0;300;400M");

	/* Button-event tracking (1002): moves only while a button is held */
	expect("1002 drag", MOUSE_MODE_BUTTON, 1, MOUSE_MOVE, 0, 3, 4, "\x1b[<32;3;4M");
	expect("1002 right drag", MOUSE_MODE_BUTTON, 0, MOUSE_MOVE, 2, 3, 4, "\x1b[MB#$");
	expect("1002 hover", MOUSE_MODE_BUTTON, 1, MOUSE_MOVE, -1, 3, 4, NULL);
	expect("1002 press", MOUSE_MODE_BUTTON, 1, MOUSE_PRESS, 0, 3, 4, "\x1b[<0;3;4M");

	/* Any-event tracking (1003): every move */
	expect("1003 hover", MOUSE_MODE_ANY, 1, MOUSE_MOVE, -1, 3, 4, "\x1b[<35;3;4M");
	expect("1003 hover classic", MOUSE_MODE_ANY, 0, MOUSE_MOVE, -1, 3, 4, "\x1b[MC#$");
	expect("1003 drag", MOUSE_MODE_ANY, 1, MOUSE_MOVE, 1, 3, 4, "\x1b[<33;3;4M");

	/* X10 (9): presses of the three buttons only */
	expect("x10 press", MOUSE_MODE_X10, 0, MOUSE_PRESS, 2, 2, 2, "\x1b[M\"\"\"");
	expect("x10 release", MOUSE_MODE_X10, 0, MOUSE_RELEASE, 0, 2, 2, NULL);
	expect("x10 wheel", MOUSE_MODE_X10, 0, MOUSE_PRESS, MOUSE_WHEEL_UP, 2, 2, NULL);
	expect("x10 move", MOUSE_MODE_X10, 0, MOUSE_MOVE, 0, 2, 2, NULL);

	/* Nonsense in, nothing out */
	expect("bad button", MOUSE_MODE_NORMAL, 1, MOUSE_PRESS, 7, 1, 1, NULL);
	expect("bad mode", 1001, 1, MOUSE_PRESS, 0, 1, 1, NULL);
	{
		char tiny[4];
		checks++;
		if (mouse_encode(tiny, sizeof(tiny), MOUSE_MODE_NORMAL, 1, MOUSE_PRESS, 0, 1, 1) != 0) {
			fails++;
			printf("FAIL tiny buffer\n");
		}
	}

	/* Mode tracking, as term.c: one tracking mode, the last set wins, resetting the current one turns it off */
	mouse_bridge_reset();
	expect_state("start", 0, 0);
	mouse_state_change(MOUSE_MODE_NORMAL, 1, NULL);
	expect_state("set 1000", 1000, 0);
	mouse_state_change(MOUSE_SGR, 1, NULL);
	expect_state("set 1006", 1000, 1);
	mouse_state_change(MOUSE_MODE_BUTTON, 1, NULL);
	expect_state("set 1002 replaces 1000", 1002, 1);
	mouse_state_change(MOUSE_MODE_NORMAL, 0, NULL);
	expect_state("reset 1000 (not current) keeps 1002", 1002, 1);
	checks++;
	if (!mouse_state_query(MOUSE_MODE_BUTTON, NULL) || mouse_state_query(MOUSE_MODE_NORMAL, NULL) ||
	    !mouse_state_query(MOUSE_SGR, NULL)) {
		fails++;
		printf("FAIL query\n");
	}
	mouse_state_change(1005, 1, NULL);
	mouse_state_change(1015, 1, NULL);
	mouse_state_change(1004, 1, NULL);
	expect_state("1004/1005/1015 ignored", 1002, 1);
	mouse_state_change(MOUSE_MODE_BUTTON, 0, NULL);
	expect_state("reset 1002", 0, 1);
	mouse_state_change(MOUSE_SGR, 0, NULL);
	expect_state("reset 1006", 0, 0);
	mouse_state_change(MOUSE_MODE_ANY, 1, NULL);
	mouse_bridge_reset();
	expect_state("disconnect", 0, 0);

	printf("%d checks, %d failed\n", checks, fails);
	return fails != 0;
}
