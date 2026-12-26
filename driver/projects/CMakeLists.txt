# Trimmed for the personal driver build: only the driver and the libraries it links.
add_subdirectory(common)
add_subdirectory(libcrossipc)
add_subdirectory(libcustomshare)
if (WIN32)
  add_subdirectory(psvr2_openvr_driver_ex)
endif()
