//! What the system calls a channel to the add-in. Revit runs on Windows only, and there it is a named pipe. On Unix no Revit is
//! ever found, but a socket in a folder takes the place of the pipe, so that the tests run there too.

pub(crate) use here::*;

#[cfg(windows)]
mod here {
    use std::io;

    use tokio::net::windows::named_pipe::{ClientOptions, NamedPipeClient};

    const PLACE: &str = r"\\.\pipe\";
    const ERROR_PIPE_BUSY: i32 = 231;

    pub type Client = NamedPipeClient;

    pub async fn connect(name: &str) -> io::Result<Client> {
        ClientOptions::new().open(format!("{PLACE}{name}"))
    }

    /// Between two clients the server has no free end of the pipe for a moment.
    pub fn is_busy(e: &io::Error) -> bool {
        e.raw_os_error() == Some(ERROR_PIPE_BUSY)
    }

    /// Names of all channels of this computer.
    pub fn names() -> io::Result<Vec<String>> {
        Ok(std::fs::read_dir(PLACE)?.filter_map(|e| e.ok()?.file_name().into_string().ok()).collect())
    }

    #[cfg(feature = "fake")]
    pub struct Server {
        path: String,
        free: tokio::net::windows::named_pipe::NamedPipeServer,
    }

    #[cfg(feature = "fake")]
    impl Server {
        pub fn open(name: &str) -> io::Result<Self> {
            let path = format!("{PLACE}{name}");
            let free = tokio::net::windows::named_pipe::ServerOptions::new().first_pipe_instance(true).create(&path)?;
            Ok(Self { path, free })
        }

        pub async fn accept(&mut self) -> io::Result<tokio::net::windows::named_pipe::NamedPipeServer> {
            self.free.connect().await?;
            let next = tokio::net::windows::named_pipe::ServerOptions::new().create(&self.path)?;
            Ok(std::mem::replace(&mut self.free, next))
        }
    }
}

#[cfg(unix)]
mod here {
    use std::io;
    use std::path::PathBuf;

    use tokio::net::UnixStream;

    pub type Client = UnixStream;

    fn place() -> PathBuf {
        std::env::temp_dir().join("archi-channels")
    }

    pub async fn connect(name: &str) -> io::Result<Client> {
        UnixStream::connect(place().join(name)).await
    }

    /// A socket keeps those who come in a queue of its own.
    pub fn is_busy(_: &io::Error) -> bool {
        false
    }

    pub fn names() -> io::Result<Vec<String>> {
        match std::fs::read_dir(place()) {
            Ok(all) => Ok(all.filter_map(|e| e.ok()?.file_name().into_string().ok()).collect()),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(vec![]),
            Err(e) => Err(e),
        }
    }

    #[cfg(feature = "fake")]
    pub struct Server {
        path: PathBuf,
        socket: tokio::net::UnixListener,
    }

    #[cfg(feature = "fake")]
    impl Server {
        pub fn open(name: &str) -> io::Result<Self> {
            std::fs::create_dir_all(place())?;
            let path = place().join(name);
            Ok(Self { socket: tokio::net::UnixListener::bind(&path)?, path })
        }

        pub async fn accept(&mut self) -> io::Result<UnixStream> {
            self.socket.accept().await.map(|(client, _)| client)
        }
    }

    /// A pipe goes away with its server, a socket leaves its file behind.
    #[cfg(feature = "fake")]
    impl Drop for Server {
        fn drop(&mut self) {
            let _ = std::fs::remove_file(&self.path);
        }
    }
}
