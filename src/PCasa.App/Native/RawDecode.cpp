// PCasa viewer-only bridge to the separately shipped dynamic LibRaw library.
// Input and temporary output are Unicode paths. The original is never written.
#include <cstdio>
#include <libraw/libraw.h>

int wmain(int argc, wchar_t** argv)
{
    if (argc != 3) return 2;
    LibRaw decoder;
    decoder.imgdata.params.use_camera_wb = 1;
    decoder.imgdata.params.output_color = 1; // sRGB
    decoder.imgdata.params.output_bps = 8;
    decoder.imgdata.params.user_flip = 0;    // PCasa applies EXIF once
    int error = decoder.open_file(argv[1]);
    if (!error) error = decoder.unpack();
    if (!error) error = decoder.dcraw_process();
    if (error) {
        std::fprintf(stderr, "%s\n", libraw_strerror(error));
        return 3;
    }
    auto* image = decoder.dcraw_make_mem_image(&error);
    if (!image || error || image->type != LIBRAW_IMAGE_BITMAP ||
        image->colors != 3 || image->bits != 8 || !image->width || !image->height ||
        image->data_size != static_cast<unsigned long long>(image->width) * image->height * 3) {
        if (image) LibRaw::dcraw_clear_mem(image);
        std::fprintf(stderr, "Invalid decoded RGB image\n");
        return 4;
    }
    FILE* output = nullptr;
    if (_wfopen_s(&output, argv[2], L"wb") || !output) {
        LibRaw::dcraw_clear_mem(image);
        return 5;
    }
    const bool success = std::fprintf(output, "P6\n%u %u\n255\n",
        static_cast<unsigned>(image->width), static_cast<unsigned>(image->height)) > 0 &&
        std::fwrite(image->data, 1, image->data_size, output) == image->data_size;
    const int closeResult = std::fclose(output);
    LibRaw::dcraw_clear_mem(image);
    return success && closeResult == 0 ? 0 : 6;
}
