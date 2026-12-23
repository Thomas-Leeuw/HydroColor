using HydroColor.Models;

namespace HydroColor.Services
{
    public class BayerPatternDemosaic
    {
        // The measured area is a square at the center of the image. Its side is this fraction of the
        // image's shortest side. The square drawn over the camera preview uses the same fraction.
        public const double MeasuredSquareFraction = 0.25;

        // The square drawn over the camera preview is slightly larger than the measured square (this fraction
        // of the preview's width), so a target that fills the drawn square is sure to fill the measured one.
        public const double DrawnSquareFraction = 0.30;

        // A capture is rejected when the measured value of any color is at or above this fraction of the sensor's range
        public const double MaxSignalFraction = 0.90;

        // The share of the pixels, in the middle of their range of values, that is averaged
        public const double MiddleFraction = 0.5;

        // The highest of the three colors' measured values as a fraction of the sensor's range (0 = black level,
        // 1 = white level). Null when the phone reports no white level.
        public static double? HighestSignalFraction(ColorChannelData<double> value, ColorChannelData<double> black, double? whiteLevel)
        {
            if (whiteLevel == null)
            {
                return null;
            }

            double w = whiteLevel.Value;
            if (w <= black.Red || w <= black.Green || w <= black.Blue)
            {
                return null;
            }

            return Math.Max((value.Red - black.Red) / (w - black.Red),
                   Math.Max((value.Green - black.Green) / (w - black.Green),
                            (value.Blue - black.Blue) / (w - black.Blue)));
        }

        // Returns a message if any color's measured value is too near the top of the sensor's range to be trusted,
        // otherwise null. Not checked when the phone reports no white level.
        public static string CheckForSaturation(ColorChannelData<double> value, ColorChannelData<double> black, double? whiteLevel)
        {
            double? highest = HighestSignalFraction(value, black, whiteLevel);
            if (highest == null || highest.Value < MaxSignalFraction)
            {
                return null;
            }

            return $"The image is too bright to measure (the signal is at {Math.Round(100 * Math.Min(highest.Value, 1))}% of the camera's range).";
        }

        public ColorChannelData<UInt16[,]> Bayer2RGB(UInt16[,] imageData, int ImageHeight, int ImageWidth, BayerFilterType bayerFilterType)
        {
            int[] Roffset = new int[2];
            int[] G1offset = new int[2];
            int[] G2offset = new int[2];
            int[] Boffset = new int[2];
            switch (bayerFilterType)
            {
                case BayerFilterType.BGGR:
                    /* B G B G
                    /  G R G R
                    /  B G B G 
                    /  G R G R
                    */
                    Roffset = new int[] { 1, 1 };
                    G1offset = new int[] { 0, 1 };
                    G2offset = new int[] { 1, 0 };
                    Boffset = new int[] { 0, 0 };

                    break;
                case BayerFilterType.GBRG:
                    /* G B G B
                    /  R G R G
                    /  G B G B 
                    /  R G R G
                    */
                    Roffset = new int[] { 1, 0 };
                    G1offset = new int[] { 0, 0 };
                    G2offset = new int[] { 1, 1 };
                    Boffset = new int[] { 0, 1 };

                    break;
                case BayerFilterType.GRBG:
                    /* G R G R
                    /  B G B G
                    /  G R G R 
                    /  B G B G
                    */
                    Roffset = new int[] { 0, 1 };
                    G1offset = new int[] { 0, 0 };
                    G2offset = new int[] { 1, 1 };
                    Boffset = new int[] { 1, 0 };
                    break;
                case BayerFilterType.RGGB:
                    /* R G R G
                    /  G B G B
                    /  R G R G 
                    /  G B G B
                    */
                    Roffset = new int[] { 0, 0 };
                    G1offset = new int[] { 0, 1 };
                    G2offset = new int[] { 1, 0 };
                    Boffset = new int[] { 1, 1 };
                    break;
                case BayerFilterType.Unknown:
                    break;
            }

            ColorChannelData<UInt16[,]> RGBImages = new ColorChannelData<UInt16[,]>();

            RGBImages.Red = new UInt16[ImageHeight / 2, ImageWidth / 2];
            RGBImages.Green = new UInt16[ImageHeight / 2, ImageWidth / 2];
            RGBImages.Blue = new UInt16[ImageHeight / 2, ImageWidth / 2];

            /* Writing out raw image data for troubleshooting
            UInt16[,] G1Image = new UInt16[ImageHeight / 2, ImageWidth / 2];
            UInt16[,] G2Image = new UInt16[ImageHeight / 2, ImageWidth / 2];
            */

            int pixelRow = 0;
            int pixelCol = 0;
            UInt16 G1;
            UInt16 G2;

            // This creates one RGB pixel for each 2x2 pixel region of the bayer image
            for (int row = 0; row < ImageHeight; row += 2)
            {
                for (int col = 0; col < ImageWidth; col += 2)
                {
                    RGBImages.Red[pixelRow, pixelCol] = imageData[row + Roffset[0], col + Roffset[1]];
                    G1 = imageData[row + G1offset[0], col + G1offset[1]];
                    G2 = imageData[row + G2offset[0], col + G2offset[1]];
                    RGBImages.Blue[pixelRow, pixelCol] = imageData[row + Boffset[0], col + Boffset[1]];

                    // take average of the two green pixels
                    // Round to nearest, halves to even, so the average of the two greens is not biased low
                    RGBImages.Green[pixelRow, pixelCol] = (UInt16)Math.Round((G1 + G2) / 2.0);

                    /* Writing out raw image data for troubleshooting
                    G1Image[pixelRow, pixelCol] = imageData[row + G1offset[0], col + G1offset[1]];
                    G2Image[pixelRow, pixelCol] = imageData[row + G2offset[0], col + G2offset[1]];
                    */

                    pixelCol += 1;
                }
                pixelCol = 0;
                pixelRow += 1;
            }

            /* Writing out raw image data for troubleshooting
            FileReaderWriter FilerWriter = new();

            FilerWriter.WriteBinaryArray2File("ImageDataR.bin", RGBImages.Red);
            FilerWriter.WriteBinaryArray2File("ImageDataG1.bin", G1Image);
            FilerWriter.WriteBinaryArray2File("ImageDataG2.bin", G2Image);
            FilerWriter.WriteBinaryArray2File("ImageDataB.bin", RGBImages.Blue);
            */

            return RGBImages;
        }

        // Converts the black level values from the raw image metadata (the DNG 'BlackLevel' entry)
        // into one black level for each color channel.
        //
        // The DNG format stores the black level as a small repeating tile, in reading order
        // (row by row, starting at the top-left of the image). Each value therefore belongs to a
        // POSITION in the tile, not to a color:
        //
        //   one value                 the same black level for every pixel
        //   four values (2x2 tile)    [0] top-left   [1] top-right
        //                             [2] bottom-left [3] bottom-right
        //
        // A 2x2 tile lines up with the 2x2 Bayer pattern, so the color at each position is given by
        // the Bayer pattern. The positions used here must match those used in Bayer2RGB above.
        //
        // Any other layout with differing values cannot be mapped to colors, so the average is used
        // for all three channels.
        public static ColorChannelData<double> GetChannelBlackLevels(IReadOnlyList<double> blackLevelValues, BayerFilterType bayerFilterType)
        {
            if (blackLevelValues == null || blackLevelValues.Count == 0)
            {
                throw new ArgumentException("The image metadata does not contain a black level.");
            }

            ColorChannelData<double> BlackLevel = new();

            bool allValuesEqual = blackLevelValues.All(value => value == blackLevelValues[0]);

            if (!allValuesEqual && blackLevelValues.Count == 4 && bayerFilterType != BayerFilterType.Unknown)
            {
                double topLeft = blackLevelValues[0];
                double topRight = blackLevelValues[1];
                double bottomLeft = blackLevelValues[2];
                double bottomRight = blackLevelValues[3];

                switch (bayerFilterType)
                {
                    case BayerFilterType.BGGR:
                        /* B G
                        /  G R
                        */
                        BlackLevel.Blue = topLeft;
                        BlackLevel.Green = (topRight + bottomLeft) / 2;
                        BlackLevel.Red = bottomRight;
                        break;
                    case BayerFilterType.GBRG:
                        /* G B
                        /  R G
                        */
                        BlackLevel.Green = (topLeft + bottomRight) / 2;
                        BlackLevel.Blue = topRight;
                        BlackLevel.Red = bottomLeft;
                        break;
                    case BayerFilterType.GRBG:
                        /* G R
                        /  B G
                        */
                        BlackLevel.Green = (topLeft + bottomRight) / 2;
                        BlackLevel.Red = topRight;
                        BlackLevel.Blue = bottomLeft;
                        break;
                    case BayerFilterType.RGGB:
                        /* R G
                        /  G B
                        */
                        BlackLevel.Red = topLeft;
                        BlackLevel.Green = (topRight + bottomLeft) / 2;
                        BlackLevel.Blue = bottomRight;
                        break;
                }
            }
            else
            {
                // A single value, a list of equal values, or a layout that cannot be mapped to colors
                double average = blackLevelValues.Average();
                BlackLevel.Red = average;
                BlackLevel.Green = average;
                BlackLevel.Blue = average;
            }

            return BlackLevel;
        }

        // Converts a raw camera image into one measured pixel value for each color channel: the mean of the
        // middle half of the pixels of the measured square (see MiddleHalfMean).
        // Used for every measurement image and by the sensitivity test, so both are processed the same way.
        public static ColorChannelData<double> GetMeasuredPixelValues(HydroColorRawImageData rawImage)
        {
            BayerPatternDemosaic BPD = new BayerPatternDemosaic();

            // Convert Byte array to Uint16 values (and reshape into 2d array).
            UInt16[,] reshapedImageData = new UInt16[rawImage.ImageHeight, rawImage.RowStride / 2];
            Buffer.BlockCopy(rawImage.RawImagePixelData, 0, reshapedImageData, 0, rawImage.ImageHeight * rawImage.RowStride);

            // Demosaic Bayer filter pattern
            ColorChannelData<UInt16[,]> RGBImages = BPD.Bayer2RGB(reshapedImageData, rawImage.ImageHeight, rawImage.ImageWidth, rawImage.BayerFilterPattern);

            // Only use the center of the image: a square whose side is a fraction of the smallest dimension
            int minDimension = Math.Min(RGBImages.Red.GetLength(0), RGBImages.Red.GetLength(1));
            int squareSize = (int)(minDimension * MeasuredSquareFraction);

            ColorChannelData<double> measured = new();
            measured.Red = BPD.GetMeasuredValue(RGBImages.Red, squareSize);
            measured.Green = BPD.GetMeasuredValue(RGBImages.Green, squareSize);
            measured.Blue = BPD.GetMeasuredValue(RGBImages.Blue, squareSize);
            return measured;
        }

        // The measured value at each of the four positions of the 2x2 color tile over the measured square, in reading
        // order (top-left, top-right, bottom-left, bottom-right). The reported color pattern is not used, so the result
        // shows where the colors really are. Sensitivity test only.
        public static double[] GetPositionValues(HydroColorRawImageData rawImage)
        {
            UInt16[,] data = new UInt16[rawImage.ImageHeight, rawImage.RowStride / 2];
            Buffer.BlockCopy(rawImage.RawImagePixelData, 0, data, 0, rawImage.ImageHeight * rawImage.RowStride);

            // The same square as GetMeasuredPixelValues, in tiles (one tile is 2x2 raw pixels)
            int tileRows = rawImage.ImageHeight / 2;
            int tileCols = rawImage.ImageWidth / 2;
            int squareSize = (int)(Math.Min(tileRows, tileCols) * MeasuredSquareFraction);
            int startRow = tileRows / 2 - squareSize / 2;
            int endRow = tileRows / 2 + squareSize / 2;
            int startCol = tileCols / 2 - squareSize / 2;
            int endCol = tileCols / 2 + squareSize / 2;

            double[] measured = new double[4];
            for (int position = 0; position < 4; position++)
            {
                int rowOffset = position / 2;
                int colOffset = position % 2;

                UInt16[] pixels = new UInt16[(endRow - startRow + 1) * (endCol - startCol + 1)];
                int i = 0;
                for (int row = startRow; row <= endRow; row++)
                {
                    for (int col = startCol; col <= endCol; col++)
                    {
                        pixels[i++] = data[2 * row + rowOffset, 2 * col + colOffset];
                    }
                }
                measured[position] = MiddleHalfMean(pixels);
            }
            return measured;
        }

        // Looks for the bands that a flickering lamp leaves in an image. The sensor is read one row after another,
        // so under a light that flickers each row catches a different part of the flicker: the rows of the measured
        // square differ in brightness and the columns do not. Uneven lighting and noise affect both alike.
        // Returns how much more the rows vary than the columns, in percent of the signal above black, after a
        // straight-line trend is taken out of each. Zero when the rows vary no more than the columns.
        // Sensitivity test only.
        public static double GetBandStrength(HydroColorRawImageData rawImage)
        {
            byte[] bytes = rawImage.RawImagePixelData;

            // The same square as GetMeasuredPixelValues, in tiles (one tile is 2x2 raw pixels)
            int tileRows = rawImage.ImageHeight / 2;
            int tileCols = rawImage.ImageWidth / 2;
            int squareSize = (int)(Math.Min(tileRows, tileCols) * MeasuredSquareFraction);
            int startRow = tileRows / 2 - squareSize / 2;
            int endRow = tileRows / 2 + squareSize / 2;
            int startCol = tileCols / 2 - squareSize / 2;
            int endCol = tileCols / 2 + squareSize / 2;

            // A tile holds one red, two green and one blue pixel, so its sum does not depend on the color pattern
            double[] rowMeans = new double[endRow - startRow + 1];
            double[] colMeans = new double[endCol - startCol + 1];
            for (int row = startRow; row <= endRow; row++)
            {
                int upper = 2 * row * rawImage.RowStride;
                int lower = upper + rawImage.RowStride;
                for (int col = startCol; col <= endCol; col++)
                {
                    int offset = 4 * col;   // two pixels of two bytes for each tile
                    double tile = BitConverter.ToUInt16(bytes, upper + offset) + BitConverter.ToUInt16(bytes, upper + offset + 2)
                                + BitConverter.ToUInt16(bytes, lower + offset) + BitConverter.ToUInt16(bytes, lower + offset + 2);
                    rowMeans[row - startRow] += tile / colMeans.Length;
                    colMeans[col - startCol] += tile / rowMeans.Length;
                }
            }

            double black = rawImage.BlackLevel.Red + 2 * rawImage.BlackLevel.Green + rawImage.BlackLevel.Blue;
            double rows = SpreadAboutTrend(rowMeans, black);
            double columns = SpreadAboutTrend(colMeans, black);
            return rows > columns ? Math.Sqrt(rows * rows - columns * columns) : 0;
        }

        // The spread of the values about their straight-line trend, in percent of their mean above black
        static double SpreadAboutTrend(double[] values, double black)
        {
            int n = values.Length;
            double meanX = (n - 1) / 2.0, meanY = values.Average();
            double sxx = 0, sxy = 0;
            for (int i = 0; i < n; i++)
            {
                sxx += (i - meanX) * (i - meanX);
                sxy += (i - meanX) * (values[i] - meanY);
            }
            double slope = sxx > 0 ? sxy / sxx : 0;

            double sum = 0;
            for (int i = 0; i < n; i++)
            {
                double d = values[i] - meanY - slope * (i - meanX);
                sum += d * d;
            }
            return meanY > black ? 100 * Math.Sqrt(sum / n) / (meanY - black) : double.NaN;
        }

        public double GetMeasuredValue(UInt16[,] Data, int PixelSquareSize)
        {
            int startRow = Data.GetLength(0) / 2 - PixelSquareSize / 2;
            int endRow = Data.GetLength(0) / 2 + PixelSquareSize / 2;
            int startCol = Data.GetLength(1) / 2 - PixelSquareSize / 2;
            int endCol = Data.GetLength(1) / 2 + PixelSquareSize / 2;

            UInt16[] pixels = new UInt16[(endRow - startRow + 1) * (endCol - startCol + 1)];
            int i = 0;

            for (int row = startRow; row <= endRow; row++)
            {
                for (int col = startCol; col <= endCol; col++)
                {
                    pixels[i++] = Data[row, col];
                }
            }
            return MiddleHalfMean(pixels);
        }

        // The value that stands for one color in the measured square: the mean of the middle half of the
        // pixels, leaving out the brightest and the darkest quarter. Like a median it ignores glint, foam and
        // dark specks.
        //
        // Why not a median: some cameras deliver raw values bunched on a coarse grid (an iPhone SE, tested
        // 2026-12-22, has most red pixels on values about 28 counts apart). A median can only land on a
        // bunch, which made red and blue scatter by about 1%. An average over the middle half is not affected.
        private static double MiddleHalfMean(UInt16[] values)
        {
            int n = values.Length;
            if (n == 0)
            {
                return 0;
            }

            Array.Sort(values);

            int lower = (int)(n * (1 - MiddleFraction) / 2);
            int upper = n - lower;
            long sum = 0;
            for (int i = lower; i < upper; i++)
            {
                sum += values[i];
            }
            return (double)sum / (upper - lower);
        }
    }
}
