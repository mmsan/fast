using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace fast {
  internal class FastException : Exception {
    public FastException(string message):base(message) {
      
    }
  }
}
