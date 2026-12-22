cmake_minimum_required(VERSION 3.16)
project(MediaWizzShell CXX RC)

# The Explorer column: a property handler, x64 only like Explorer itself.
#   Visual Studio:  cmake -S . -B build -A x64 && cmake --build build --config Release
#   MinGW-w64:      cmake -S . -B build -DCMAKE_TOOLCHAIN_FILE=mingw.cmake -DCMAKE_BUILD_TYPE=Release && cmake --build build
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
add_compile_definitions(UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00)

add_library(MediaWizzShell SHARED Dll.cpp PropertyHandler.cpp MediaWizzShell.def Version.rc)
set_target_properties(MediaWizzShell PROPERTIES PREFIX "")
target_link_libraries(MediaWizzShell PRIVATE ole32 oleaut32 shell32 shlwapi propsys advapi32 uuid)

if(MSVC)
  target_compile_options(MediaWizzShell PRIVATE /W4 /WX /utf-8 /permissive- /guard:cf)
  target_link_options(MediaWizzShell PRIVATE /guard:cf)
  set_property(TARGET MediaWizzShell PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
else()
  target_compile_options(MediaWizzShell PRIVATE -Wall -Wextra -Werror -O2 -finput-charset=UTF-8)
  target_link_options(MediaWizzShell PRIVATE -static -static-libgcc -static-libstdc++ -s)
endif()
