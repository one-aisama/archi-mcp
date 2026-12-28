//! `picture <drawing.dxf> <out.png> [wall layers, comma separated] [opening layers] [width] [x0,y0,x1,y1]`

use archi_drawings::{Extents, PictureRequest, Request, picture};

fn main() -> Result<(), String> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let [drawing, out, rest @ ..] = &args[..] else { return Err("picture <drawing.dxf> <out.png> [wall layers] [opening layers] [width] [x0,y0,x1,y1]".into()) };
    let list = |i: usize| rest.get(i).map(|s| s.split(',').filter(|s| !s.is_empty()).map(str::to_owned).collect::<Vec<_>>()).unwrap_or_default();
    let walls = list(0);
    let mut request = PictureRequest { walls: (!walls.is_empty()).then(|| Request { wall_layers: walls, opening_layers: list(1), ..Request::default() }), ..PictureRequest::default() };
    if let Some(width) = rest.get(2) {
        request.width_px = width.parse().map_err(|e| format!("width: {e}"))?;
    }
    if let Some([x0, y0, x1, y1]) = rest.get(3).map(|_| list(3).iter().filter_map(|v| v.parse().ok()).collect::<Vec<f64>>()).as_deref() {
        request.area_mm = Some(Extents { min_mm: [*x0, *y0], max_mm: [*x1, *y1] });
    }
    let start = std::time::Instant::now();
    let made = picture(drawing, &request).map_err(|e| e.to_string())?;
    let took = start.elapsed();
    std::fs::write(out, &made.png).map_err(|e| e.to_string())?;
    println!("{}x{}, {} bytes, {took:?}, walls {}, unclear {}", made.width_px, made.height_px, made.png.len(), made.walls, made.unclear.len());
    println!("{}", serde_json::to_string(&made).map_err(|e| e.to_string())?);
    Ok(())
}
