libjxl 0.12.0 runtime for the SyncTERM JPEG XL APC (native/apc_image.c), from MSYS2 UCRT64 prebuilt packages:
  https://repo.msys2.org/mingw/ucrt64/
    mingw-w64-ucrt-x86_64-libjxl-0.12.0-1-any.pkg.tar.zst       libjxl.dll libjxl_cms.dll libjxl_threads.dll, include/jxl
    mingw-w64-ucrt-x86_64-brotli-1.2.0-1-any.pkg.tar.zst        libbrotlicommon/dec/enc.dll
    mingw-w64-ucrt-x86_64-highway-1.4.0-3-any.pkg.tar.zst       libhwy.dll
    mingw-w64-ucrt-x86_64-lcms2-2.19.1-1-any.pkg.tar.zst        liblcms2-2.dll
    mingw-w64-ucrt-x86_64-gcc-libs-16.2.0-3-any.pkg.tar.zst     libstdc++-6.dll libgcc_s_seh-1.dll
    mingw-w64-ucrt-x86_64-libwinpthread-14.0.0.r375...-1-any    libwinpthread-1.dll
All DLLs import only these and the Windows UCRT (api-ms-win-crt-*, in Windows 10+).
They ship in a jxl\ subfolder and load with LOAD_WITH_ALTERED_SEARCH_PATH, so the generic GCC runtime
names never sit in the app folder. Licenses for each package are in licenses\.
53bd8cfdf5138cb8f9d96d6459c480b9256d17036f840e59ff2ac2ac03f37685  bin/libjxl.dll
