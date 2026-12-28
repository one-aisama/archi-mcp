//! How a picture is written. One that is too heavy is written again with fewer colours of its own, and a photograph that
//! is still too heavy is made smaller: its colours say more than its size.

use tiny_skia::Pixmap;

use crate::ReadError;

/// A heavier picture than this is written again.
const MAX_PNG: usize = 900_000;
/// Colours are counted by the upper bits of red, green and blue.
const BITS: u32 = 5;
const SHADES: usize = 256;
/// A picture where so many points are neither white nor grey is seen for its colours.
const COLOURFUL: f64 = 0.2;
const GREY: u8 = 24;
const TRIES: usize = 6;

/// Points of nearly the same colour.
#[derive(Clone, Copy, Default)]
struct Bin {
    count: f64,
    sum: [f64; 3],
}

impl Bin {
    fn colour(&self) -> [f64; 3] {
        self.sum.map(|v| v / self.count)
    }
}

/// Bins that share one shade of the picture, and along which colour they differ most.
struct Group {
    bins: Vec<usize>,
    colour: [f64; 3],
    by: usize,
    spread: f64,
}

impl Group {
    fn new(bins: Vec<usize>, all: &[Bin]) -> Self {
        let count: f64 = bins.iter().map(|&i| all[i].count).sum();
        let colour = [0, 1, 2].map(|k| bins.iter().map(|&i| all[i].sum[k]).sum::<f64>() / count.max(1.0));
        let spread = [0, 1, 2].map(|k| bins.iter().map(|&i| all[i].count * (all[i].colour()[k] - colour[k]).powi(2)).sum::<f64>());
        let by = (0..3).max_by(|&a, &b| spread[a].total_cmp(&spread[b])).unwrap_or(0);
        Group { bins, colour, by, spread: spread[by] }
    }
}

fn bin(p: &[u8; 4]) -> usize {
    p[..3].iter().fold(0, |all, v| all << BITS | usize::from(v >> (8 - BITS)))
}

/// The shades that stand for all the colours of the picture, and the shade of each point.
fn own(pixels: &[[u8; 4]]) -> (Vec<u8>, Vec<u8>) {
    let mut all = vec![Bin::default(); 1 << (3 * BITS)];
    for p in pixels {
        let one = &mut all[bin(p)];
        one.count += 1.0;
        (0..3).for_each(|k| one.sum[k] += f64::from(p[k]));
    }
    let mut groups = vec![Group::new((0..all.len()).filter(|&i| all[i].count > 0.0).collect(), &all)];
    while groups.len() < SHADES {
        let Some(widest) = (0..groups.len()).max_by(|&a, &b| groups[a].spread.total_cmp(&groups[b].spread)) else { break };
        if groups[widest].spread < 1.0 {
            break;
        }
        let Group { bins, colour, by, .. } = groups.swap_remove(widest);
        let (low, high): (Vec<usize>, Vec<usize>) = bins.into_iter().partition(|&i| all[i].colour()[by] <= colour[by]);
        groups.extend([low, high].into_iter().filter(|g| !g.is_empty()).map(|g| Group::new(g, &all)));
    }
    let mut shades = vec![0_u8; all.len()];
    for (number, group) in groups.iter().enumerate() {
        group.bins.iter().for_each(|&i| shades[i] = number as u8);
    }
    let palette = groups.iter().flat_map(|g| g.colour.map(|v| v.round() as u8)).collect();
    (palette, pixels.iter().map(|p| shades[bin(p)]).collect())
}

fn write(pixmap: &Pixmap, palette: Option<Vec<u8>>, data: &[u8]) -> Result<Vec<u8>, ReadError> {
    let mut out = Vec::new();
    let mut encoder = png::Encoder::new(&mut out, pixmap.width(), pixmap.height());
    encoder.set_color(if palette.is_some() { png::ColorType::Indexed } else { png::ColorType::Rgb });
    encoder.set_depth(png::BitDepth::Eight);
    encoder.set_compression(png::Compression::Balanced);
    if let Some(palette) = palette {
        encoder.set_palette(palette);
    }
    encoder.write_header().and_then(|mut w| w.write_image_data(data)).map_err(|e| ReadError::new(format!("The PNG could not be written: {e}")))?;
    Ok(out)
}

/// With all the colours when that is not too heavy, else with as many as a palette holds. The picture is opaque, so it is
/// written without the alpha channel.
fn lightest(pixmap: &Pixmap) -> Result<Vec<u8>, ReadError> {
    let (pixels, _) = pixmap.data().as_chunks::<4>();
    let full = write(pixmap, None, &pixels.iter().flat_map(|p| [p[0], p[1], p[2]]).collect::<Vec<_>>())?;
    if full.len() <= MAX_PNG {
        return Ok(full);
    }
    let (palette, points) = own(pixels);
    write(pixmap, Some(palette), &points)
}

/// A drawing keeps its size: one that is still too heavy is written in four shades of each of red, green and blue.
pub fn encode(pixmap: &Pixmap) -> Result<Vec<u8>, ReadError> {
    let png = lightest(pixmap)?;
    if png.len() <= MAX_PNG {
        return Ok(png);
    }
    let (pixels, _) = pixmap.data().as_chunks::<4>();
    let shade = |v: u8| (u16::from(v) + 42) / 85;
    let points: Vec<u8> = pixels.iter().map(|p| (shade(p[0]) * 16 + shade(p[1]) * 4 + shade(p[2])) as u8).collect();
    let palette = (0..64u8).flat_map(|i| [i / 16 * 85, i / 4 % 4 * 85, i % 4 * 85]).collect();
    write(pixmap, Some(palette), &points)
}

fn is_colourful(pixmap: &Pixmap) -> bool {
    let (pixels, _) = pixmap.data().as_chunks::<4>();
    let coloured = pixels.iter().filter(|p| p[0].max(p[1]).max(p[2]) - p[0].min(p[1]).min(p[2]) > GREY).count();
    coloured as f64 >= COLOURFUL * pixels.len() as f64
}

/// Every point is the mean of those that it stands for.
fn smaller(pixmap: &Pixmap, share: f64) -> Option<Pixmap> {
    let size = [pixmap.width(), pixmap.height()].map(|v| v as usize);
    let less = size.map(|v| ((v as f64 * share).round() as usize).clamp(1, v));
    let mut out = Pixmap::new(less[0] as u32, less[1] as u32)?;
    let part = |k: usize, i: usize| i * size[k] / less[k]..((i + 1) * size[k] / less[k]).max(i * size[k] / less[k] + 1);
    let (from, _) = pixmap.data().as_chunks::<4>();
    let (to, _) = out.data_mut().as_chunks_mut::<4>();
    for (i, point) in to.iter_mut().enumerate() {
        let (columns, rows) = (part(0, i % less[0]), part(1, i / less[0]));
        let count = (columns.len() * rows.len()) as u32;
        let mut sum = [0_u32; 4];
        for y in rows {
            from[y * size[0] + columns.start..y * size[0] + columns.end].iter().for_each(|p| (0..4).for_each(|k| sum[k] += u32::from(p[k])));
        }
        *point = sum.map(|v| ((v + count / 2) / count) as u8);
    }
    Some(out)
}

/// A printed page may be a photograph: that one is made smaller until it is light enough. Its new size is given then.
pub fn encode_page(pixmap: &Pixmap) -> Result<(Vec<u8>, Option<[u32; 2]>), ReadError> {
    let png = lightest(pixmap)?;
    if png.len() <= MAX_PNG {
        return Ok((png, None));
    }
    if !is_colourful(pixmap) {
        return Ok((encode(pixmap)?, None));
    }
    let (mut share, mut weight) = (1.0, png.len());
    for _ in 0..TRIES {
        share *= (MAX_PNG as f64 / weight as f64).sqrt() * 0.93;
        let Some(small) = smaller(pixmap, share) else { break };
        let png = lightest(&small)?;
        if png.len() <= MAX_PNG {
            return Ok((png, Some([small.width(), small.height()])));
        }
        weight = png.len();
    }
    Ok((encode(pixmap)?, None))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Wood in the sun: a warm colour that goes over into the sky, with a grain that no compression likes.
    fn photograph(width: u32, height: u32) -> Pixmap {
        let mut out = Pixmap::new(width, height).unwrap();
        let mut grain = 12_345_u32;
        let (points, _) = out.data_mut().as_chunks_mut::<4>();
        for (i, p) in points.iter_mut().enumerate() {
            grain = grain.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
            let down = (i as u32 / width) as f64 / f64::from(height);
            let noise = f64::from(grain >> 27) - 16.0;
            let colour = [185.0 - 90.0 * down, 120.0 + 20.0 * down, 60.0 + 130.0 * down].map(|v| (v + noise).clamp(0.0, 255.0) as u8);
            *p = [colour[0], colour[1], colour[2], 255];
        }
        out
    }

    fn colours(png: &[u8]) -> (u32, Vec<[u8; 3]>) {
        let mut decoder = png::Decoder::new(std::io::Cursor::new(png));
        decoder.set_transformations(png::Transformations::EXPAND);
        let mut reader = decoder.read_info().unwrap();
        let mut data = vec![0; reader.output_buffer_size().unwrap()];
        reader.next_frame(&mut data).unwrap();
        (reader.info().width, data.as_chunks::<3>().0.to_vec())
    }

    #[test]
    fn a_photograph_keeps_its_colours_and_gives_up_its_size() {
        let whole = photograph(1800, 1200);
        let (png, size) = encode_page(&whole).unwrap();
        let [width, height] = size.expect("too heavy as it is");
        assert!(png.len() <= MAX_PNG && width >= 600, "{} {width}x{height}", png.len());
        let (seen, points) = colours(&png);
        assert_eq!(seen, width);
        // The mean colour of the upper and of the lower strip is what it was.
        let mean = |part: &[[u8; 3]]| [0, 1, 2].map(|k| part.iter().map(|p| f64::from(p[k])).sum::<f64>() / part.len() as f64);
        let strip = points.len() / 10;
        for (found, right) in [(mean(&points[..strip]), [180.0, 121.0, 66.0]), (mean(&points[points.len() - strip..]), [99.0, 138.0, 183.0])] {
            assert!(found.iter().zip(right).all(|(a, b)| (a - b).abs() < 6.0), "{found:?} is not {right:?}");
        }
        // No point jumps to a colour that is not there, as brown did to pink.
        assert!(points[..strip].iter().all(|p| p[0] > p[1] && p[1] > p[2]), "wood stays brown");
    }

    #[test]
    fn a_heavy_drawing_keeps_its_size() {
        let mut sheet = photograph(1800, 1200);
        let (points, _) = sheet.data_mut().as_chunks_mut::<4>();
        for p in points {
            let grey = p[0] / 2 + 60;
            *p = [grey, grey, grey, 255];
        }
        let (png, size) = encode_page(&sheet).unwrap();
        assert_eq!(size, None);
        assert_eq!(colours(&png).0, 1800);
    }

    #[test]
    fn few_colours_stay_as_they_are() {
        let points: Vec<[u8; 4]> = [[25, 25, 25, 255], [0, 125, 60, 255], [140, 40, 180, 255], [255, 255, 255, 255]].repeat(5);
        let (palette, shades) = own(&points);
        let back: Vec<[u8; 3]> = shades.iter().map(|&i| [0, 1, 2].map(|k| palette[usize::from(i) * 3 + k])).collect();
        assert!(back.iter().zip(&points).all(|(a, b)| a[..] == b[..3]), "{back:?}");
    }
}
