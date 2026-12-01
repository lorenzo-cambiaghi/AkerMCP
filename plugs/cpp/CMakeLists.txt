cmake_minimum_required(VERSION 3.16)
project(akermcp_plug CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# The plug is one header: an engine adds this folder to its include path and links the platform's sockets.
add_library(akermcp_plug INTERFACE)
target_include_directories(akermcp_plug INTERFACE ${CMAKE_CURRENT_SOURCE_DIR})
find_package(Threads REQUIRED)
target_link_libraries(akermcp_plug INTERFACE Threads::Threads)
if(WIN32)
  target_link_libraries(akermcp_plug INTERFACE ws2_32)
endif()

add_executable(minimal examples/minimal/main.cpp)
target_link_libraries(minimal PRIVATE akermcp_plug)

enable_testing()
add_executable(plug_tests tests/plug_tests.cpp)
target_link_libraries(plug_tests PRIVATE akermcp_plug)
add_test(NAME plug_tests COMMAND plug_tests)

if(MSVC)
  target_compile_options(minimal PRIVATE /W4 /utf-8)
  target_compile_options(plug_tests PRIVATE /W4 /utf-8)
else()
  target_compile_options(minimal PRIVATE -Wall -Wextra)
  target_compile_options(plug_tests PRIVATE -Wall -Wextra)
endif()
