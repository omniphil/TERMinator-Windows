# Builds tracetest.wasm: the TRACE v2 example module (run in WSL/Linux). It is also what gamesandbox_probe tests with.
WASI_SDK ?= $(HOME)/tools/wasi-sdk-34.0-x86_64-linux
CC = $(WASI_SDK)/bin/clang

CFLAGS = --target=wasm32-wasip1-threads -O2 -msimd128 -pthread -mexec-model=reactor \
         -Wall -Wextra -std=c11 -I../include
LDFLAGS = -Wl,--import-memory,--export-memory,--shared-memory,--max-memory=67108864 \
          -Wl,--export=wasi_thread_start -Wl,--strip-all

all: tracetest.wasm gputest.wasm gpu2test.wasm fracbench.wasm scaletest.wasm

tracetest.wasm: tracetest.c ../include/trace_api.h
	$(CC) $(CFLAGS) tracetest.c $(LDFLAGS) -o $@

# scaletest logs the optional trace_on_scale export (1.1.6)
scaletest.wasm: scaletest.c ../include/trace_api.h
	$(CC) $(CFLAGS) scaletest.c $(LDFLAGS) -o $@

# gputest draws on the player's graphics card (trace_gpu.h)
gputest.wasm: gputest.c ../include/trace_api.h ../include/trace_gpu.h
	$(CC) $(CFLAGS) gputest.c $(LDFLAGS) -lm -o $@

# gpu2test tests trace_gpu.h version 2 (needs a gpu2=1 host)
gpu2test.wasm: gpu2test.c ../include/trace_api.h ../include/trace_gpu.h
	$(CC) $(CFLAGS) gpu2test.c $(LDFLAGS) -lm -o $@

# fracbench measures the player's GPU with a Mandelbrot shader (see fracbench.c)
fracbench.wasm: fracbench.c ../include/trace_api.h ../include/trace_gpu.h
	$(CC) $(CFLAGS) fracbench.c $(LDFLAGS) -lm -o $@

clean:
	rm -f tracetest.wasm gputest.wasm gpu2test.wasm fracbench.wasm scaletest.wasm

.PHONY: all clean
