set -e
export PATH=/c/msys64/mingw64/bin:/c/msys64/usr/bin:$PATH
cd /c/Users/Juri/AppData/Local/Temp/js8/JS8Call-improved-master
cp ../js8cli.cpp tools/js8cli.cpp
MOC=$(ls /c/msys64/mingw64/share/qt6/bin/moc.exe 2>/dev/null || ls /c/msys64/mingw64/bin/moc.exe 2>/dev/null || ls /c/msys64/mingw64/share/qt6/libexec/moc.exe)
echo "moc: $MOC"
mkdir -p build
CXXF="-std=gnu++20 -O2 -I. -I/c/msys64/mingw64/include/qt6 -I/c/msys64/mingw64/include/qt6/QtCore -DQT_NO_DEBUG -DQT_CORE_LIB"
$MOC -I. -I/c/msys64/mingw64/include/qt6 -I/c/msys64/mingw64/include/qt6/QtCore JS8_Mode/JS8.h -o build/moc_JS8.cpp
$MOC -I. -I/c/msys64/mingw64/include/qt6 -I/c/msys64/mingw64/include/qt6/QtCore JS8_Mode/JS8.cpp -o JS8_Mode/JS8.moc
g++ $CXXF -c build/moc_JS8.cpp -o build/moc_JS8.o
$MOC -I. -I/c/msys64/mingw64/include/qt6 -I/c/msys64/mingw64/include/qt6/QtCore JS8_Main/Varicode.h -o build/moc_Varicode.cpp
g++ $CXXF -c build/moc_Varicode.cpp -o build/moc_Varicode.o
g++ $CXXF -c JS8_Mode/FrequencyTracker.cpp -o build/FrequencyTracker.o
g++ $CXXF -c tools/js8cli.cpp -o build/js8cli.o
[ -f build/Varicode.o ] || g++ $CXXF -c JS8_Main/Varicode.cpp -o build/Varicode.o
[ -f build/DecodedText.o ] || g++ $CXXF -c JS8_Mode/DecodedText.cpp -o build/DecodedText.o
[ -f build/JSC.o ] || g++ $CXXF -c JS8_JSC/JSC.cpp -o build/JSC.o
[ -f build/JSC_list.o ] || g++ $CXXF -c JS8_JSC/JSC_list.cpp -o build/JSC_list.o
[ -f build/JSC_map.o ] || g++ $CXXF -c JS8_JSC/JSC_map.cpp -o build/JSC_map.o
g++ -o build/js8cli.exe build/js8cli.o build/moc_JS8.o build/FrequencyTracker.o build/Varicode.o build/DecodedText.o build/JSC.o build/JSC_list.o build/JSC_map.o build/moc_Varicode.o -L/c/msys64/mingw64/lib -lQt6Core -lfftw3f -static-libgcc -static-libstdc++ -lpthread
ls -la build/js8cli.exe
