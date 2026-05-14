using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace AQueen.Tests
{
    public class MockWebHostingEnvironment : IWebHostEnvironment
    {
        public IFileProvider WebRootFileProvider { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public string ApplicationName { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public IFileProvider ContentRootFileProvider { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public string ContentRootPath { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }

        public string EnvironmentName
        {
            get { return Environments.Development; }
            set => throw new NotImplementedException();
        }

        string IWebHostEnvironment.WebRootPath
        {
            get { return LocalConfig.WebHostingEnvironmentRoot; }
            set => throw new NotImplementedException();
        }
    }
}
